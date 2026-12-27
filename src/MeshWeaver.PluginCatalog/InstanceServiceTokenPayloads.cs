using System.Text.Json;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// The wire contract of <c>POST /api/instances/service-token</c>: a registered instance presents its
/// <c>mwi_</c> key and receives a short-lived <c>mw_</c> token of the service identity a global admin
/// linked to it. One place for both sides, like <see cref="SyncTokenPayloads"/>.
///
/// <para>Not the same thing as <see cref="SyncTokenPayloads.Route"/>: that token answers "which
/// packages may this instance pull" and carries no mesh identity. This one IS a mesh identity, with the
/// grants of its service. See <c>Doc/Architecture/InstanceIdentity</c>.</para>
/// </summary>
public static class InstanceServiceTokenPayloads
{
    /// <summary>The route the endpoint is mapped under.</summary>
    public const string Route = "/api/instances/service-token";

    /// <summary>Serializer options both sides use (Web camelCase).</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The lifetime of every issued token. Not negotiable: a caller cannot ask for longer.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    /// <summary>The request body; an empty body asks for an unscoped token.</summary>
    public sealed record Request
    {
        /// <summary>Scopes to limit the token to. They only ever narrow what the identity is granted.</summary>
        public IReadOnlyCollection<string>? Scopes { get; init; }
    }

    /// <summary>The success response.</summary>
    public sealed record Response
    {
        /// <summary>The token, presented as <c>Authorization: Bearer</c>.</summary>
        public string AccessToken { get; init; } = "";

        /// <summary>Always <c>Bearer</c>.</summary>
        public string TokenType { get; init; } = "Bearer";

        /// <summary>Seconds until the token stops authenticating.</summary>
        public int ExpiresIn { get; init; }

        /// <summary>The service object id the token signs in as (<c>svc-…</c>).</summary>
        public string Identity { get; init; } = "";
    }

    /// <summary>The refusal body: one sentence naming what is missing.</summary>
    public sealed record Refusal
    {
        /// <summary>Why no token was issued.</summary>
        public string Error { get; init; } = "";
    }
}
