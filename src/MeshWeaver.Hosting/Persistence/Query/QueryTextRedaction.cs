using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace MeshWeaver.Hosting.Persistence.Query;

/// <summary>
/// The query text the fan-in echoes for ATTRIBUTION, with the VALUE of every personal predicate
/// replaced by <see cref="Placeholder"/>. These places take their query text from here: the stall
/// terminal's fault (its message and its <c>Query</c>), the timeout report handed to every
/// <c>ITimeoutTerminalObserver</c>, the fan-in's warnings, and the storage adapter provider's
/// "pipeline threw" / "stopped" lines (MeshWeaver.Plugins#6931).
///
/// <para>Public so that a store provider built outside this assembly (the PostgreSQL, SQLite and
/// Cosmos hosts) redacts the query text it echoes the same way, instead of growing its own
/// pattern that drifts from this one.</para>
///
/// <para>That text leaves the process. A log line is shipped to the log store, and a fault message
/// reaches error telemetry and the issues filed from it. A directory lookup shaped
/// <c>nodeType:User partitions:all content.email:...</c> carries a person's address as its value, so
/// echoing it verbatim copied that address into every one of those places. An operator needs the
/// query's SHAPE to find the stalled provider (which node type, which partitions, which fields), and
/// the shape is kept. Only two things are replaced:</para>
/// <list type="bullet">
///   <item>the value of a field whose last segment names contact data (<c>email</c>,
///     <c>emailAddress</c>, <c>e-mail</c>, <c>mail</c>, <c>phone</c>, <c>phoneNumber</c>,
///     <c>mobile</c>, <c>mobileNumber</c>), joined, hyphenated or snake_case
///     (<c>e_mail</c>, <c>email_address</c>, <c>phone_number</c>), whether the value is bare,
///     quoted or a list;</item>
///   <item>any bare e-mail address anywhere in the text, such as a typed autocomplete prefix.</item>
/// </list>
///
/// <para>Never interpolate a raw query into a log line or a fault message: pass it through
/// <see cref="Redact"/> first.</para>
/// </summary>
public static partial class QueryTextRedaction
{
    /// <summary>What a redacted value reads as in the echoed text.</summary>
    public const string Placeholder = "<redacted>";

    /// <summary>Returns the query text with every personal value replaced by
    /// <see cref="Placeholder"/>. Null and empty input are returned unchanged.</summary>
    /// <param name="query">The query text as the caller wrote it.</param>
    [return: NotNullIfNotNull("query")]
    public static string? Redact(string? query)
    {
        if (string.IsNullOrEmpty(query))
            return query;
        var withoutValues = PersonalPredicate().Replace(query, m => m.Groups["key"].Value + Placeholder);
        return EmailAddress().Replace(withoutValues, Placeholder);
    }

    // `key` is a field path whose LAST segment names contact data, up to and including its colon.
    // - The lookbehind rules out a match inside a word (`hotmail:`, `x.gmail:`).
    // - The keyword must be followed directly by the colon, so `emailVerified:` is not contact data.
    // - The keyword's parts may be joined, hyphenated or underscored (`phoneNumber`, `e-mail`,
    //   `phone_number`): no naming convention may carry a value past the redaction.
    // `value` is one of: a double- or single-quoted string, a parenthesised or bracketed list, or a
    // bare token that runs up to the next whitespace, closing parenthesis or quote.
    // The bare token runs THROUGH a pipe on purpose: inside a value a pipe is the value
    // alternation (`path:A|B|C`, see MeshQuery.MergeQueryNamespaces), so stopping there would
    // leave every alternative after the first in the text. The fan-in joins queries with " | ",
    // and those spaces end the token.
    [GeneratedRegex(
        @"(?<![\w.])(?<key>(?:[A-Za-z_][\w-]*\.)*(?:e[-_]?mail(?:[-_]?address)?|mail|phone(?:[-_]?number)?|mobile(?:[-_]?number)?):)(?<value>""[^""]*""|'[^']*'|\([^)]*\)|\[[^\]]*\]|[^\s)'""]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PersonalPredicate();

    // A bare e-mail address: a local part, an @, and a domain with at least one dot.
    [GeneratedRegex(
        @"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)+",
        RegexOptions.CultureInvariant)]
    private static partial Regex EmailAddress();
}
