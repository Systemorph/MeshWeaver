using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

// Same namespace as IMeshContentTypeRegistry, for the same reason (see the note there).
namespace MeshWeaver.Mesh.Services;

/// <summary>
/// Which members of a JSON content object a CLR type can NOT carry. System.Text.Json ignores a
/// member its target does not declare, so deserialising content into a type that lacks one
/// SUCCEEDS and returns a plausible object with that value gone — no exception, no log line.
///
/// <para>That is harmless on a read and permanent on a write. A package update that adds a member
/// to a content record and, in the same release, writes data for it into an EXISTING node is the
/// case that made it permanent (MeshWeaver#9604): the write reaches the node's own hub, still the
/// activation bound to the OLDER build, whose record has no such member, so the member's data was
/// dropped on the way into storage while the upsert reported success.</para>
/// </summary>
public static class ContentMemberCoverage
{
    /// <summary>
    /// The members of <paramref name="content"/> (other than <c>$type</c>) that
    /// <paramref name="contentType"/> does not declare, in ordinal order. Empty when the type
    /// carries every member, when it has a <see cref="JsonExtensionDataAttribute"/> buffer (which
    /// round-trips what it does not declare), when the content is not an object, when the type's
    /// JSON shape is not an object (its own converter, a dictionary), or when no contract can be
    /// built for the type.
    /// </summary>
    /// <param name="content">The authored content.</param>
    /// <param name="contentType">The CLR type it would be deserialised into.</param>
    /// <param name="options">The options that deserialisation uses (they decide member naming).</param>
    /// <returns>The members the type would drop.</returns>
    public static IReadOnlyList<string> Undeclared(JsonElement content, Type contentType, JsonSerializerOptions options)
    {
        if (content.ValueKind != JsonValueKind.Object || HasExtensionDataBuffer(contentType))
            return [];

        HashSet<string> declared;
        try
        {
            var typeInfo = options.GetTypeInfo(contentType);
            // 🚨 Only an OBJECT contract declares members. A type serialised by its own
            // [JsonConverter], or as a dictionary, reports NO properties — so every member would
            // read as undeclared and its content would be kept as JSON forever (review of #9632).
            // Such a type carries its members its own way; nothing here can say it drops one.
            if (typeInfo.Kind != JsonTypeInfoKind.Object)
                return [];
            declared = typeInfo.Properties
                .Select(p => p.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
        {
            return [];
        }

        return content.EnumerateObject()
            .Select(p => p.Name)
            .Where(n => !string.Equals(n, "$type", StringComparison.Ordinal) && !declared.Contains(n))
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    [ThreadStatic] private static int losslessDepth;

    /// <summary>
    /// Whether the current thread is inside a <see cref="Lossless"/> scope: <c>$type</c>-tagged
    /// objects are then typed only when their type carries every member, and otherwise stay a
    /// <see cref="JsonElement"/>.
    /// </summary>
    public static bool IsLossless => losslessDepth > 0;

    /// <summary>
    /// Opens a SYNCHRONOUS scope in which deserialisation must not narrow content (see
    /// <see cref="IsLossless"/>). Taken around the deserialisation that produces a value about to be
    /// COMMITTED by a node's owner — the merge of a write — where a member the owner's build cannot
    /// represent would otherwise be dropped and persisted without it (MeshWeaver#9604). Reads keep
    /// the ordinary typing, so code on that build still gets its own record for content it can
    /// carry. Thread-bound by design: the deserialisation it covers is one synchronous call.
    /// </summary>
    /// <returns>The scope; dispose it on the same thread.</returns>
    public static IDisposable Lossless()
    {
        losslessDepth++;
        return new LosslessScope();
    }

    private sealed class LosslessScope : IDisposable
    {
        private bool disposed;

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            losslessDepth--;
        }
    }

    private static bool HasExtensionDataBuffer(Type contentType)
        => contentType.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Any(p => p.IsDefined(typeof(JsonExtensionDataAttribute), inherit: true));
}
