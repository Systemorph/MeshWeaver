using System.Collections.Concurrent;
using System.Net;
using System.Reactive.Disposables;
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
///
/// <para><b>A 429 is a pace, not a refusal of the key.</b> The other instance limits how often one
/// registration may exchange its key. Its <c>Retry-After</c> is waited out here, by every caller of that
/// registration, and the exchange is then asked again.</para>
/// </summary>
public sealed class InstanceSignIn(IMessageHub hub, RegistryTokenResolver resolver) : IInstanceSignIn
{
    /// <summary>How long before its expiry a cached token stops being reused.</summary>
    internal static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);

    /// <summary>The longest one call waits for a target that asked for a pause. Past it the call fails as
    /// a connection problem, which its caller retries on its own schedule; the pause itself still holds.</summary>
    internal static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(60);

    /// <summary>The pause taken from a 429 that names none.</summary>
    private static readonly TimeSpan DefaultPause = TimeSpan.FromSeconds(30);

    private static readonly HttpClient SharedHttp = new(new HttpClientHandler { AllowAutoRedirect = false });

    private readonly ConcurrentDictionary<string, (string Token, DateTimeOffset ExpiresAt)> tokens =
        new(StringComparer.Ordinal);

    // Until when a target asked this registration to pause, per host and key: the other side counts per
    // instance, whatever scopes were asked for.
    private readonly ConcurrentDictionary<string, DateTimeOffset> pauses = new(StringComparer.Ordinal);

    // The exchange under way per registration, which is what the other side counts.
    private readonly ConcurrentDictionary<string, Lazy<IObservable<Turn>>> running = new(StringComparer.Ordinal);

    // What those exchanges run on: ends with the hub, and each one leaves it when it is done.
    private readonly CompositeDisposable connections = OwnedBy(hub);

    private static CompositeDisposable OwnedBy(IMessageHub hub)
    {
        var owned = new CompositeDisposable();
        hub.RegisterForDisposal(owned);
        return owned;
    }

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
                var registration = $"{origin}|{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))}";
                return Obtain(origin, key, wanted, registration, LongestWait);
            });
        });

    /// <summary>
    /// The cached token, else a new one, after any pause the target asked for. One exchange runs per
    /// registration at a time (<see cref="ExchangeInTurn"/>), so the end of a pause is not a burst.
    /// </summary>
    private IObservable<string> Obtain(
        string origin, string key, IReadOnlyCollection<string> scopes, string registration, TimeSpan patience) =>
        Observable.Defer(() =>
        {
            var cacheKey = $"{registration}|{string.Join(' ', scopes)}";
            var now = Clock.GetUtcNow();
            if (tokens.TryGetValue(cacheKey, out var hit) && hit.ExpiresAt - now > RefreshMargin)
                return Observable.Return(hit.Token);
            if (pauses.TryGetValue(registration, out var until) && until > now)
            {
                var wait = until - now;
                return wait > patience
                    ? Observable.Throw<string>(new HttpRequestException(
                        $"{origin} asks this installation to sign in less often; it can ask again in "
                        + $"{Math.Ceiling(wait.TotalSeconds)} s. The registration key was not refused.",
                        null, HttpStatusCode.TooManyRequests))
                    : Observable.Timer(wait).SelectMany(_ =>
                        Obtain(origin, key, scopes, registration, patience - wait));
            }
            return ExchangeInTurn(origin, key, scopes, registration, cacheKey).SelectMany(turn =>
                turn.CacheKey != cacheKey ? Obtain(origin, key, scopes, registration, patience)
                : turn.Failure is { } failure ? Observable.Throw<string>(failure)
                : turn.Token is { } token ? Observable.Return(token)
                : Obtain(origin, key, scopes, registration, patience));
        });

    /// <summary>
    /// One exchange per registration at a time. Who wants the same token gets its answer; who wants another
    /// one learns that the turn is over and starts again. What the target answered is recorded, and the turn
    /// given up, before anybody hears of it, and a new turn looks it up first: nobody asks a second time for
    /// what was just answered, and nobody meets a turn that is already over.
    /// </summary>
    private IObservable<Turn> ExchangeInTurn(
        string origin, string key, IReadOnlyCollection<string> scopes, string registration, string cacheKey) =>
        running.GetOrAdd(registration, _ => new Lazy<IObservable<Turn>>(() =>
            Observable.Defer(() =>
            {
                var now = Clock.GetUtcNow();
                if (tokens.TryGetValue(cacheKey, out var hit) && hit.ExpiresAt - now > RefreshMargin)
                    return Observable.Return<string?>(hit.Token);
                if (pauses.TryGetValue(registration, out var until) && until > now)
                    return Observable.Return<string?>(null);
                return Exchange(origin, key, scopes).Select(outcome => Record(outcome, registration, cacheKey));
            })
            .Select(token => new Turn(cacheKey, token, null))
            .Catch((Exception failure) => Observable.Return(new Turn(cacheKey, null, failure)))
            // Do, not Finally: Finally would run after the waiting callers were told, and they would meet the
            // old turn again. Every exchange ends in exactly one Turn; only the hub's end cuts one short, and
            // then nothing starts here any more.
            .Do(_ => running.TryRemove(registration, out var _))
            .PublishLast()
            .AutoConnectOwnedBy(connections, hub.ServiceProvider.GetRequiredService<ReleaseLane>(), nameof(InstanceSignIn)))).Value;

    /// <summary>How one exchange ended, and for which token: the token, a failure, or neither when the
    /// target asked for a pause.</summary>
    private sealed record Turn(string CacheKey, string? Token, Exception? Failure);

    private string? Record(Outcome outcome, string registration, string cacheKey)
    {
        // Expired entries go with every exchange, so a rotated key leaves nothing behind.
        var now = Clock.GetUtcNow();
        foreach (var old in tokens.Where(t => t.Value.ExpiresAt <= now))
            tokens.TryRemove(old);
        foreach (var over in pauses.Where(p => p.Value <= now))
            pauses.TryRemove(over);
        if (outcome.Answer is not { } answer)
        {
            pauses[registration] = now + outcome.Pause;
            return null;
        }
        tokens[cacheKey] = (answer.AccessToken, now.AddSeconds(answer.ExpiresIn));
        return answer.AccessToken;
    }

    /// <summary>What <c>Retry-After</c> asks for, in either of its forms; at least a second, so an
    /// answer of "0" cannot make a loop.</summary>
    private TimeSpan PauseOf(HttpResponseMessage response)
    {
        var asked = response.Headers.RetryAfter is not { } header ? DefaultPause
            : header.Delta ?? header.Date - Clock.GetUtcNow() ?? DefaultPause;
        return asked > TimeSpan.FromSeconds(1) ? asked : TimeSpan.FromSeconds(1);
    }

    /// <summary>One exchange: the token, or how long the target asked to wait before the next one.</summary>
    private sealed record Outcome(InstanceServiceTokenPayloads.Response? Answer, TimeSpan Pause);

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

    private IObservable<Outcome> Exchange(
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
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                return new Outcome(null, PauseOf(response));
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(
                    $"{origin} did not sign this installation in ({(int)response.StatusCode}): {Reason(body)}");
            var answer = JsonSerializer.Deserialize<InstanceServiceTokenPayloads.Response>(
                body, InstanceServiceTokenPayloads.Json);
            return answer is { AccessToken.Length: > 0, ExpiresIn: > 0 }
                ? new Outcome(answer, TimeSpan.Zero)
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
