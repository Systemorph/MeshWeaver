using System.Collections.Concurrent;
using System.Reactive.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// <see cref="IInstanceSignIn"/> over the registration this installation already holds: the configured
/// or stored <c>mwi_</c> key, exchanged at <see cref="InstanceServiceTokenPayloads.Route"/>.
///
/// <para>🚨 <b>The key goes only to the host it was issued by.</b> The caller's URL can come from a
/// node a space editor wrote, so it is compared with the URL recorded beside the key — scheme, host and
/// port — before anything is sent. The credential's node path is not enough: it folds the host to
/// dashes, and two different hosts can fold to the same path.</para>
/// </summary>
public sealed class InstanceSignIn(IMessageHub hub, RegistryTokenResolver resolver) : IInstanceSignIn
{
    /// <summary>How long before its expiry a cached token stops being reused.</summary>
    internal static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);

    private static readonly HttpClient SharedHttp = new(new HttpClientHandler { AllowAutoRedirect = false });

    private readonly ConcurrentDictionary<string, (string Token, DateTimeOffset ExpiresAt)> tokens =
        new(StringComparer.Ordinal);

    /// <summary>The clock a cached token is judged by; a test replaces it.</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>The HTTP client; a test replaces it. It never follows a redirect, which could carry the
    /// key to another host.</summary>
    internal HttpClient Http { get; init; } = SharedHttp;

    /// <inheritdoc />
    public IObservable<string> Token(string instanceUrl, IReadOnlyCollection<string>? scopes = null) =>
        Observable.Defer(() =>
        {
            if (Origin(instanceUrl) is not { } origin)
                return Fail($"'{instanceUrl}' is not a usable instance address: https is required "
                            + "(http only for this machine).");
            return Key(origin).Take(1).DefaultIfEmpty("").SelectMany(key =>
            {
                if (!key.StartsWith(InstanceKeys.KeyPrefix, StringComparison.Ordinal))
                    return Fail($"This installation is not registered with {origin}, so it has no key to "
                                + "sign in with. Register it there first.");
                var wanted = (scopes ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim())
                    .Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToList();
                var cacheKey = $"{origin}|{string.Join(' ', wanted)}|"
                    + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
                if (tokens.TryGetValue(cacheKey, out var hit) && hit.ExpiresAt - Clock.GetUtcNow() > RefreshMargin)
                    return Observable.Return(hit.Token);
                return Exchange(origin, key, wanted).Select(answer =>
                {
                    // Expired entries go with every exchange, so a rotated key leaves nothing behind.
                    var now = Clock.GetUtcNow();
                    foreach (var old in tokens.Where(t => t.Value.ExpiresAt <= now))
                        tokens.TryRemove(old);
                    tokens[cacheKey] = (answer.AccessToken, Clock.GetUtcNow().AddSeconds(answer.ExpiresIn));
                    return answer.AccessToken;
                });
            });
        });

    /// <summary>The scheme, host and port of <paramref name="url"/>, or null when a key may not be sent
    /// there: plain http is accepted for the local machine only. Pure.</summary>
    internal static string? Origin(string? url) =>
        Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
        && string.IsNullOrEmpty(uri.UserInfo)
            ? uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant()
            : null;

    private IObservable<string> Key(string origin)
    {
        var options = hub.ServiceProvider.GetService<PluginCatalogOptions>();
        var configured = options is null
            ? null
            : RegistryTokenResolver.WithLegacyTokens(options, options.EffectiveRegistries)
                .FirstOrDefault(r => Origin(r.Url) == origin);
        return !string.IsNullOrWhiteSpace(configured?.Token)
            ? Observable.Return(configured.Token.Trim())
            : resolver.StoredKeyIssuedBy(origin);
    }

    private IObservable<InstanceServiceTokenPayloads.Response> Exchange(
        string origin, string key, IReadOnlyCollection<string> scopes)
    {
        var pool = hub.ServiceProvider.GetService<IoPoolRegistry>()?.Get(IoPoolNames.Http) ?? IoPool.Unbounded;
        return pool.Invoke(async ct =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, origin + InstanceServiceTokenPayloads.Route);
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {key}");
            request.Content = new StringContent(
                JsonSerializer.Serialize(
                    new InstanceServiceTokenPayloads.Request { Scopes = scopes.Count == 0 ? null : scopes },
                    InstanceServiceTokenPayloads.Json),
                Encoding.UTF8, "application/json");
            using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(
                    $"{origin} did not sign this installation in ({(int)response.StatusCode}): {Reason(body)}");
            var answer = JsonSerializer.Deserialize<InstanceServiceTokenPayloads.Response>(
                body, InstanceServiceTokenPayloads.Json);
            return answer is { AccessToken.Length: > 0, ExpiresIn: > 0 }
                ? answer
                : throw new InvalidOperationException($"{origin} answered the sign-in without a token.");
        });
    }

    private static string Reason(string body)
    {
        try
        {
            return JsonSerializer.Deserialize<InstanceServiceTokenPayloads.Refusal>(
                body, InstanceServiceTokenPayloads.Json) is { Error.Length: > 0 } refusal
                ? refusal.Error
                : "no reason given";
        }
        catch (JsonException)
        {
            return "no reason given; that instance may run a version without instance sign-in";
        }
    }

    private static IObservable<string> Fail(string reason) =>
        Observable.Throw<string>(new InvalidOperationException(reason));
}
