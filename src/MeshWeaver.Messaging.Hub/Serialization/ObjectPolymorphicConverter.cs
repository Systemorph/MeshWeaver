using System.Text.Json;
using System.Text.Json.Serialization;
using MeshWeaver.Domain;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Messaging.Serialization;

/// <summary>
/// Custom converter for object types that handles polymorphic serialization/deserialization
/// using the type registry and $type discriminator.
/// </summary>
public class ObjectPolymorphicConverter(
    ITypeRegistry typeRegistry,
    ILogger? logger = null,
    SerializationDepthGuard? depthGuard = null,
    MeshWeaver.Mesh.Services.IMeshContentTypeRegistry? contentTypeRegistry = null) : JsonConverter<object>
{
    // Depth accounting across the NESTED serializer sessions this converter spawns (see
    // SerializationDepthGuard): without it a self-referencing graph recurses one C# stack level
    // per edge while every fresh session resets writer depth to 0 — MaxDepth never trips and the
    // process dies of native stack exhaustion (SIGABRT). Shared with the other session-spawning
    // standard converters of the same options; instance state, dies with the hub.
    private readonly SerializationDepthGuard depthGuard = depthGuard ?? new();

    // Warn at most once per unregistered $type (per hub/options instance) so the receiving-hub diagnostic
    // can never become a log storm. Instance field — dies with the hub's serializer options (no static state).
    // Bounded: '$type' is payload-controlled, so the dedup set is capped (adversarial junk types stop being
    // deduped past the cap — they log per occurrence, which is visible, not a memory-DoS) and very long
    // names are truncated before caching/logging.
    private const int MaxWarnedTypeNames = 1000;

    // 🚨 #6674 — the promise in the parenthesis is CONDITIONAL. A converter cannot see what the value
    // is nested in: when it is a mesh node's content, a read seam that holds the node (the stream
    // cache's GetStream/GetQuery) writes the path-bearing line; for any other `object` payload — a
    // message, a request member — nothing does, and this line is the whole record.
    private const string UnbindableRegisteredTypeWarning =
        "Content for '{TypeName}' could not be deserialized; preserving raw JSON (a converter cannot see "
        + "what the value is nested in — if it is a mesh node's content, the read seam that holds the node "
        + "logs its path; for any other object payload, such as a message, this line is the only record)";
    private const int MaxTypeNameLogLength = 256;

    // A deferred verdict is decided at the settle by looking the ORIGINAL '$type' up again (a
    // truncated display name would never resolve, so a valid long name — a closed generic's full
    // name is easily past 256 — would be warned as missing although it registered). Names longer
    // than this are not deferred but warned at the read, so the deferred list stays bounded in
    // bytes as well as in count.
    private const int MaxDeferredTypeNameLength = 4096;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> warnedUnregisteredRead = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> warnedUnbindableRead = new();
    private int warnCapNoticed;

    private static string DisplayName(string typeName) =>
        typeName.Length > MaxTypeNameLogLength ? typeName[..MaxTypeNameLogLength] + "… (truncated)" : typeName;

    private void WarnUnregisteredDeserialization(string typeName)
    {
        if (logger is null)
            return;
        var displayName = DisplayName(typeName);
        if (!IsFirstWarning(warnedUnregisteredRead, displayName))
            return;
        // 🚨 #7318 — during a replica's boot registration window this sentence is not decidable
        // yet: a runtime-compiled NodeType's content type registers only when the registration pass
        // reaches it, and boot-time readers run before that. The registry keeps the warning and
        // writes it at the settle iff the ORIGINAL name still does not resolve; outside the window
        // (and on a host without the pass) it is written here, at the read, as always.
        if (typeName.Length <= MaxDeferredTypeNameLength
            && contentTypeRegistry?.DeferUnresolvedWarning(typeName, () => LogUnregistered(displayName)) == true)
            return;
        LogUnregistered(displayName);
    }

    // The '$type' resolves mesh-wide but its JSON does not bind to that type: a DATA problem, never a
    // missing registration — so it is never deferred to the boot window (the settle would find the
    // name resolving and drop it) and never worded as "NOT registered". Once per name.
    private void WarnUnbindableMeshWideType(string typeName)
    {
        if (logger is null)
            return;
        var displayName = DisplayName(typeName);
        if (!IsFirstWarning(warnedUnbindableRead, displayName))
            return;
        logger.LogWarning(UnbindableRegisteredTypeWarning, displayName);
    }

    private bool IsFirstWarning(System.Collections.Concurrent.ConcurrentDictionary<string, byte> warned, string displayName)
    {
        if (warned.Count >= MaxWarnedTypeNames)
        {
            // Cap reached: stop caching (bounded memory) AND stop logging (bounded log volume) —
            // one notice marks the transition. Real systems have dozens of distinct types; only
            // payload-controlled junk '$type' storms ever get here.
            if (System.Threading.Interlocked.Exchange(ref warnCapNoticed, 1) == 0)
                logger?.LogWarning(
                    "Unregistered-$type warning cap ({Max} distinct names) reached — further distinct "
                    + "unregistered '$type' values will not be logged (payload-controlled junk?).",
                    MaxWarnedTypeNames);
            return false;
        }
        return warned.TryAdd(displayName, 0);
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> warnedNarrowing = new(StringComparer.Ordinal);

    private void WarnNarrowingRefused(Type type, IReadOnlyList<string> dropped)
    {
        var members = string.Join(", ", dropped);
        if (logger is null || !warnedNarrowing.TryAdd(type.FullName + "|" + members, 0))
            return;
        logger.LogWarning(
            "A write carries content of '{ContentType}' with {Count} member(s) this hub's build of the type "
            + "does not declare: {Members}. The content is kept as written instead of being typed, which "
            + "would drop them from storage (MeshWeaver#9604). The hub predates the type's newest build; "
            + "a recycle binds it.",
            type.Name, dropped.Count, members);
    }

    private void LogUnregistered(string typeName)
    {
        logger?.LogWarning(
            "Received '$type':'{TypeName}' which is NOT registered in this (receiving) hub — it can only be read "
            + "as an untyped JsonElement (the value renders empty / reactive waits time out). Register it in this "
            + "hub too (WithType(typeof({TypeName}), nameof({TypeName}))): a $type must be registered in the "
            + "RECEIVING hub as well as the sending one.",
            typeName, typeName, typeName);
    }

    /// <summary>
    /// Determines whether this converter applies. It only handles the open <see langword="object"/>
    /// type; concrete types are handled by their own type info.
    /// </summary>
    /// <param name="typeToConvert">The type being considered for conversion.</param>
    /// <returns><c>true</c> only when <paramref name="typeToConvert"/> is exactly <see langword="object"/>.</returns>
    public override bool CanConvert(Type typeToConvert)
    {
        return typeToConvert == typeof(object);
    }

    /// <summary>
    /// Reads a value typed as <see langword="object"/>. Scalars (string, number, bool, null) are
    /// materialized as their CLR primitives, arrays as a cloned <see cref="JsonElement"/>, and objects
    /// are resolved via the $type discriminator against the type registry (falling back to a cloned
    /// <see cref="JsonElement"/> when no/unknown discriminator is present).
    /// </summary>
    /// <param name="reader">The reader positioned at the value to deserialize.</param>
    /// <param name="typeToConvert">The declared target type (<see langword="object"/>).</param>
    /// <param name="options">The serializer options in effect.</param>
    /// <returns>The materialized value, or <c>null</c> for a JSON null token.</returns>
    public override object? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        // Handle different JSON token types
        switch (reader.TokenType)
        {
            case JsonTokenType.String:
                return reader.GetString();
            case JsonTokenType.Number:
                // Try to determine if it's an integer or decimal
                if (reader.TryGetInt32(out var intValue))
                    return intValue;
                if (reader.TryGetInt64(out var longValue))
                    return longValue;
                return reader.GetDouble();
            case JsonTokenType.True:
                return true;
            case JsonTokenType.False:
                return false;
            case JsonTokenType.Null:
                return null;
            case JsonTokenType.StartObject:
                return ReadObject(ref reader, options);
            case JsonTokenType.StartArray:
                // For arrays, deserialize as JsonElement and let the application handle it
                using (var doc = JsonDocument.ParseValue(ref reader))
                {
                    return doc.RootElement.Clone();
                }
            default:
                throw new JsonException($"Unexpected token type: {reader.TokenType}");
        }
    }
    private object ReadObject(ref Utf8JsonReader reader, JsonSerializerOptions options)
    {
        // 🚨 The common shape — "$type" first, a registered type, no reference metadata — is read
        // STRAIGHT from the reader (MeshWeaver#5555). The general path below materialises the object
        // as a JsonDocument (a byte[] copy of the value plus its metadata database) and then as a
        // UTF-16 string (2× the bytes) only to deserialize that string again — and it does so once
        // PER NESTING LEVEL, because every `object`-typed member re-enters this method. That is the
        // String ≈ 2 × Byte[] + JsonDocument signature the [HEAPSTEP] sampler found dominating every
        // multi-hundred-MiB heap step on both portals.
        // A lossless scope (a write's commit, MeshWeaver#9604) needs the element to check the
        // members against the type, so it takes the general path.
        if (!ContentMemberCoverage.IsLossless
            && TryReadRegisteredTypeFromReader(ref reader, options, out var direct))
            return direct;

        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;

        // Strip metadata properties like $id that can cause positioning issues
        var cleanedElement = StripMetadataProperties(root);

        // Check if this object has a type discriminator
        if (cleanedElement.TryGetProperty(EntitySerializationExtensions.TypeProperty, out var typeElement))
        {
            var typeName = typeElement.GetString();
            if (!string.IsNullOrEmpty(typeName) && typeRegistry.TryGetType(typeName, out var typeInfo))
            {
                // 🚨 A write being committed must not narrow what it carries (MeshWeaver#9604): a
                // member this hub's build of the type lacks — one a newer build added — would be
                // dropped here and persisted without it. Keep the JSON whole instead — but only while
                // a newer build of the type is KNOWN. Otherwise the member may be one this build
                // REMOVED, and keeping the JSON would persist the stale member forever and leave the
                // owner's `Content is T` null after every write (review of #9632).
                if (ContentMemberCoverage.IsLossless
                    && typeInfo is { Type: var heldType }
                    && contentTypeRegistry?.IsSuperseded(heldType) == true
                    && ContentMemberCoverage.Undeclared(cleanedElement, heldType, options) is { Count: > 0 } dropped)
                {
                    WarnNarrowingRefused(heldType, dropped);
                    return cleanedElement.Clone();
                }
                try
                {
                    // Deserialize to the specific type using cleaned JSON
                    // Normalize to ensure $type is first (required for parameterized constructor types)
                    return (options.UnmappedMemberHandling == JsonUnmappedMemberHandling.Disallow
                            && typeInfo!.Type.IsSealed
                        ? JsonElementNormalizer.DeserializeIgnoringDiscriminator(
                            cleanedElement, typeInfo.Type, options)
                        : JsonElementNormalizer.Deserialize(cleanedElement, typeInfo!.Type, options))!;
                }
                catch (Exception ex) when (JsonElementNormalizer.KeepsRawJson(ex, options))
                {
                    // Registered type but the stored JSON no longer fits it. Don't throw
                    // (a throw faults the node read → wedged grain); preserve the raw JSON
                    // so the node stays readable/repairable. Logged loud, not swallowed.
                    logger?.LogWarning(ex,
                        UnbindableRegisteredTypeWarning,
                        typeName);
                    return cleanedElement.Clone();
                }
            }
            else if (!string.IsNullOrEmpty(typeName))
            {
                // 🚨 Self-heal BEFORE warning: a dynamically-compiled NodeType's content type can never be
                // registered on this hub the static way. PolymorphicTypeInfoResolver deliberately refuses to
                // adopt collectible-assembly types into a long-lived per-hub TypeRegistry (a per-compile CLR
                // identity would poison every later $type resolution and pin the assembly), so the ONLY hub
                // that can resolve "$type":"PluginContent" / "GuidelineReference" is the one whose
                // MeshDataSource.WithContentType declared it. Every OTHER hub that receives the same node —
                // the domain-agnostic cache hub, the routing hub, a sibling per-node hub — degraded it to a
                // bare JsonElement here, and downstream `Content is X` / `as X` then silently failed
                // ("renders empty", layout areas "cannot be found").
                //
                // IMeshContentTypeRegistry is the mesh-wide, options-independent $type→CLR-Type map that
                // exists for exactly this. It was consulted at the two MeshNodeStreamCache seams but NOT
                // here — the FIRST place the degrade happens — so a type the process demonstrably knew still
                // arrived untyped. Deserialising to the concrete type explicitly is not "adopting" it: no
                // registry entry is created on this hub, so none of the stale-identity/pinning reasoning
                // above is violated. It is the same recovery ContentAs<T> performs at the consumer, done
                // once, centrally, instead of being every consumer's problem.
                var recovered = contentTypeRegistry?.TryRecover(cleanedElement, options);
                if (recovered is not null)
                    return recovered;

                // The name resolves mesh-wide, so the recovery failed on BINDING (e.g. an object where the
                // record declares a string): a data problem, reported as such and never deferred. Asked
                // again once the name resolves, so a registration landing between the two calls types the
                // value instead of being reported as unbindable.
                if (contentTypeRegistry is not null && contentTypeRegistry.TryResolveByDiscriminator(typeName, out var meshWideType))
                {
                    recovered = contentTypeRegistry.TryRecover(cleanedElement, options);
                    if (recovered is not null)
                        return recovered;
                    // A recovery refused because the type cannot carry every member (MeshWeaver#9604)
                    // is not a binding problem: the registry has named the members, and the JSON is
                    // kept whole below. The registry decides that refusal BEFORE it binds, on this
                    // same predicate, so a binding failure never hides behind it.
                    if (!contentTypeRegistry.IsSuperseded(meshWideType)
                        || ContentMemberCoverage.Undeclared(cleanedElement, meshWideType, options).Count == 0)
                        WarnUnbindableMeshWideType(typeName);
                }
                else
                {
                    // Genuinely unresolvable anywhere in the process: a type must be registered in the RECEIVING
                    // hub as well as the sending one. Warn once per type so the missing registration is found fast.
                    WarnUnregisteredDeserialization(typeName);
                }
            }
        }

        // If no type discriminator or unknown type, return as JsonElement
        return cleanedElement.Clone();
    }

    /// <summary>
    /// Deserializes an object whose FIRST property is a registered <c>$type</c> directly from the
    /// reader — no <see cref="JsonDocument"/>, no string. Declines (returns false, reader untouched)
    /// for every other shape, which the general path then handles exactly as before: <c>$type</c>
    /// elsewhere or absent, an unregistered type (self-heal + warning), or reference metadata
    /// (<c>$id</c>/<c>$ref</c>/…, which the general path strips).
    /// </summary>
    private bool TryReadRegisteredTypeFromReader(
        ref Utf8JsonReader reader, JsonSerializerOptions options, out object result)
    {
        result = null!;
        // Probe on a COPY: Utf8JsonReader is a struct, so declining leaves the caller's reader at the
        // StartObject it was handed. A converter's reader holds the whole value (System.Text.Json
        // reads ahead before invoking a custom converter), so TrySkip only fails on malformed input,
        // and then the general path produces the same error it always did.
        var probe = reader;
        if (!probe.Read() || probe.TokenType != JsonTokenType.PropertyName
            || !probe.ValueTextEquals(EntitySerializationExtensions.TypeProperty))
            return false;
        if (!probe.Read() || probe.TokenType != JsonTokenType.String)
            return false;
        var typeName = probe.GetString();
        if (string.IsNullOrEmpty(typeName) || !typeRegistry.TryGetType(typeName, out var typeInfo))
            return false;

        while (probe.Read() && probe.TokenType == JsonTokenType.PropertyName)
        {
            // The reference-metadata names StripMetadataProperties removes: those shapes take the
            // general path so the strip still applies.
            if (probe.ValueTextEquals("$id") || probe.ValueTextEquals("$ref")
                || probe.ValueTextEquals("$values") || probe.ValueTextEquals("$defs"))
                return false;
            if (!probe.Read() || !probe.TrySkip())
                return false;
        }
        if (probe.TokenType != JsonTokenType.EndObject)
            return false;

        var start = reader;
        try
        {
            if (options.UnmappedMemberHandling == JsonUnmappedMemberHandling.Disallow
                && typeInfo!.Type.IsSealed)
            {
                using var document = JsonDocument.ParseValue(ref reader);
                result = JsonElementNormalizer.DeserializeIgnoringDiscriminator(
                    document.RootElement, typeInfo.Type, options)!;
                return true;
            }
            result = JsonSerializer.Deserialize(ref reader, typeInfo!.Type, options)!;
            return true;
        }
        catch (Exception ex) when (JsonElementNormalizer.KeepsRawJson(ex, options))
        {
            // Same contract as the general path: a registered type whose stored JSON no longer fits
            // is preserved as raw JSON (a throw faults the node read → wedged grain), logged loud.
            logger?.LogWarning(ex,
                UnbindableRegisteredTypeWarning,
                typeName);
            reader = start;
            using var doc = JsonDocument.ParseValue(ref reader);
            result = doc.RootElement.Clone();
            return true;
        }
    }

    private static JsonElement StripMetadataProperties(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return element;

        var metadataProps = new[] { "$id", "$ref", "$values", "$defs" };
        var hasMetadata = false;

        foreach (var prop in metadataProps)
        {
            if (element.TryGetProperty(prop, out _))
            {
                hasMetadata = true;
                break;
            }
        }

        if (!hasMetadata)
            return element;

        // Create a new object without metadata properties
        using var stream = new MemoryStream();
        using var writer = new Utf8JsonWriter(stream);

        writer.WriteStartObject();
        foreach (var property in element.EnumerateObject())
        {
            if (!metadataProps.Contains(property.Name))
            {
                property.WriteTo(writer);
            }
        }
        writer.WriteEndObject();
        writer.Flush();

        var jsonBytes = stream.ToArray();
        using var doc = JsonDocument.Parse(jsonBytes);
        return doc.RootElement.Clone();
    }

    /// <summary>
    /// Writes a value typed as <see langword="object"/>. Primitives are written directly; ValueTuples
    /// and registered complex types are wrapped with a $type discriminator so they can be read back
    /// polymorphically; types with a dedicated converter are delegated to it; unregistered types are
    /// serialized without a discriminator.
    /// </summary>
    /// <param name="writer">The writer to emit JSON to.</param>
    /// <param name="value">The value to serialize; <c>null</c> is written as a JSON null.</param>
    /// <param name="options">The serializer options in effect.</param>
    public override void Write(Utf8JsonWriter writer, object? value, JsonSerializerOptions options)
    {
        if (value == null)
        {
            writer.WriteNullValue();
            return;
        }

        if (value is JsonElement je)
        {
            je.WriteTo(writer);
            return;
        }

        var valueType = value.GetType();

        // 🚨 A bare System.Object (`new object()` — a lock, an identity token) has no members, so it
        // is `{}`. It must be answered HERE: every branch below serializes the value AS its runtime
        // type, and for `object` that type's converter is this one, so the call re-entered this
        // Write with the same value until the depth guard tripped (#8746: "Serialization depth 65
        // exceeds MaxDepth 64 while serializing 'System.Object'" on a delivery whose Properties
        // carried SynchronizationStream's own-write token) — or, on the unregistered branch, which
        // reuses the same writer and so never reaches the guard, until the stack died. Not a cycle.
        if (valueType == typeof(object))
        {
            writer.WriteStartObject();
            writer.WriteEndObject();
            return;
        }

        // For primitive types, write directly
        if (valueType == typeof(string))
        {
            writer.WriteStringValue((string)value);
        }
        else if (valueType == typeof(int))
        {
            writer.WriteNumberValue((int)value);
        }
        else if (valueType == typeof(long))
        {
            writer.WriteNumberValue((long)value);
        }
        else if (valueType == typeof(double))
        {
            writer.WriteNumberValue((double)value);
        }
        else if (valueType == typeof(float))
        {
            writer.WriteNumberValue((float)value);
        }
        else if (valueType == typeof(decimal))
        {
            writer.WriteNumberValue((decimal)value);
        }
        else if (valueType == typeof(bool))
        {
            writer.WriteBooleanValue((bool)value);
        }
        else
        {
            // Special handling for ValueTuple types - they need type information for proper deserialization
            if (IsValueTuple(valueType))
            {
                // Register the ValueTuple type and serialize with type information
                var typeName = typeRegistry.GetOrAddType(valueType);
                // Nested serializer session: its fresh writer restarts depth at 0, so account the
                // depth consumed so far via the guard — otherwise a cyclic graph recurses past every
                // MaxDepth check and exhausts the native stack (SIGABRT).
                // 🚨 UTF-8, never a string — see the comment on the registered-type branch below
                // (issues #3046 / #3048).
                byte[] utf8;
                using (depthGuard.Enter(writer, options, valueType))
                    utf8 = JsonSerializer.SerializeToUtf8Bytes(value, valueType, options);
                using var doc = JsonDocument.Parse(utf8);

                writer.WriteStartObject();
                writer.WriteString(EntitySerializationExtensions.TypeProperty, typeName);

                // For ValueTuple, copy the properties from the serialized JSON
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in doc.RootElement.EnumerateObject())
                    {
                        if (property.Name != EntitySerializationExtensions.TypeProperty)
                        {
                            property.WriteTo(writer);
                        }
                    }
                }
                else
                {
                    // If it's not an object (shouldn't happen for ValueTuple), serialize as value
                    writer.WritePropertyName("Value");
                    doc.WriteTo(writer);
                }

                writer.WriteEndObject();
            }
            // Check if this type has a specific converter that should handle it
            else if (HasSpecificConverter(valueType, options))
            {
                // Let the specific converter handle it without adding type information
                JsonSerializer.Serialize(writer, value, valueType, options);
            }
            // For complex types, serialize with type information if registered
            else if (typeRegistry.TryGetCollectionName(valueType, out var typeName))
            {
                // Create a wrapper object with type discriminator.
                // Nested serializer session (fresh writer, depth restarts at 0): account the depth
                // consumed so far via the guard so a self-referencing graph trips MaxDepth as a
                // JsonException instead of recursing per edge until the native stack dies (SIGABRT).
                // 🚨 SERIALIZE TO UTF-8 BYTES, NOT TO A STRING — issues #3046 / #3048.
                //
                // This nested session exists only to inject a $type property ahead of the object's
                // own, and it used to do it via a UTF-16 string: JsonSerializer.Serialize(...)
                // materialised the whole object — large raw payloads and all — as a string (2× the
                // bytes, on the large-object heap, and its writer rented up to 3× to transcode the
                // RawJson member into it), and JsonDocument.Parse(string) then transcoded that
                // string back to UTF-8 (up to 3× again) to parse it. Two full transcodes and two
                // full copies, to add one property. Both production stacks in the 2026-09-02 burst
                // land inside this dance — Utf8JsonWriter.TranscodeAndWriteRawValue →
                // SharedArrayPool.Rent on the way in, JsonDocument.Parse(ReadOnlyMemory<char>) on
                // the way back — and both threw OutOfMemoryException.
                //
                // SerializeToUtf8Bytes produces the SAME JSON in the encoding JsonDocument already
                // wants, so the round trip costs one buffer instead of four and neither transcode
                // happens at all.
                byte[] utf8;
                using (depthGuard.Enter(writer, options, valueType))
                    utf8 = JsonSerializer.SerializeToUtf8Bytes(value, valueType, options);
                using var doc = JsonDocument.Parse(utf8);

                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    writer.WriteStartObject();
                    writer.WriteString(EntitySerializationExtensions.TypeProperty, typeName);

                    // Copy all properties from the original object
                    foreach (var property in doc.RootElement.EnumerateObject())
                    {
                        if (property.Name != EntitySerializationExtensions.TypeProperty)
                        {
                            property.WriteTo(writer);
                        }
                    }

                    writer.WriteEndObject();
                }
                else
                {
                    // For non-object types, just serialize normally
                    JsonSerializer.Serialize(writer, value, valueType, options);
                }
            }
            else
            {
                // Type not registered, serialize without type information
                JsonSerializer.Serialize(writer, value, valueType, options);
            }
        }
    }
    private static bool HasSpecificConverter(Type valueType, JsonSerializerOptions options)
    {
        // Check if there's a specific converter for this type
        foreach (var converter in options.Converters)
        {
            if (converter.CanConvert(valueType) && converter.GetType() != typeof(ObjectPolymorphicConverter))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsValueTuple(Type type)
    {
        if (!type.IsGenericType)
            return false;

        var genericTypeDefinition = type.GetGenericTypeDefinition();
        return genericTypeDefinition == typeof(ValueTuple<>) ||
               genericTypeDefinition == typeof(ValueTuple<,>) ||
               genericTypeDefinition == typeof(ValueTuple<,,>) ||
               genericTypeDefinition == typeof(ValueTuple<,,,>) ||
               genericTypeDefinition == typeof(ValueTuple<,,,,>) ||
               genericTypeDefinition == typeof(ValueTuple<,,,,,>) ||
               genericTypeDefinition == typeof(ValueTuple<,,,,,,>) ||
               genericTypeDefinition == typeof(ValueTuple<,,,,,,,>);
    }
}
