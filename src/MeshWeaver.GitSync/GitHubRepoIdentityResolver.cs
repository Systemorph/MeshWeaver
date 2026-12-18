using System.Reactive.Disposables;
using System.Reactive.Linq;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.GitSync;

/// <summary>
/// Answers "which repository is this url ACTUALLY pointing at right now" — GitHub's own
/// <c>full_name</c> for the repository, which FOLLOWS a rename — and remembers the answer for a
/// bounded time so asking is never a per-delivery network call.
///
/// <para>🚨 <b>Why a stored url stops matching.</b> A GitHub repository can be renamed and every
/// stored url keeps working: the old name 301-redirects, so git, <c>gh</c>, the REST API and the
/// sync itself all carry on. What breaks is EQUALITY. A webhook payload always carries the
/// repository's CURRENT name, so a config that stored the old one can never string-match it again —
/// <c>education</c> vs <c>MeshWeaver.Education</c> is not a casing difference any comparer can
/// bridge. That is issue #1856: ten Spaces stopped importing for four days while every delivery
/// reported success.</para>
///
/// <para><b>This is a FALLBACK, never the hot path.</b> The caller compares stored strings first
/// (free, and correct for every repository that was never renamed) and only asks here when NOTHING
/// matched — the rare case that is either a rename or a genuinely foreign repository. The answer is
/// then cached, so even a hook that matches nothing at all costs one lookup per repository per
/// <see cref="Ttl"/>, not one per delivery.</para>
///
/// <para><b>The cache EXPIRES, deliberately.</b> A canonical name is a fact with a shelf life: a
/// repository can be renamed AGAIN, and a resolution that failed once (a token that could not see a
/// private repository, a transport blip) must not become the permanent answer. Every entry — a
/// resolved name just as much as an "unknown" — is therefore re-resolved once it is older than
/// <see cref="Ttl"/>. The timestamp lives INSIDE the cached value, so it can never disagree with the
/// answer it stamps.</para>
///
/// <para>Reactive end to end: the GitHub read is an <see cref="IIoPool"/>-bridged leaf inside
/// <see cref="IGitHubRepoClient.GetCanonicalRepository"/>; nothing here awaits anything.</para>
/// </summary>
/// <param name="repoClient">The GitHub seam that performs the lookup.</param>
/// <param name="credentials">Per-user GitHub credentials — the identity that already syncs the repository.</param>
/// <param name="appTokens">The GitHub App installation identity, used when the user has no credential.</param>
/// <param name="timeProvider">Clock behind the TTL (injected so expiry is testable without waiting).</param>
/// <param name="logger">Optional logger.</param>
public sealed class GitHubRepoIdentityResolver(
    IGitHubRepoClient repoClient,
    GitHubCredentialService credentials,
    GitHubAppTokenService? appTokens = null,
    TimeProvider? timeProvider = null,
    ILogger<GitHubRepoIdentityResolver>? logger = null) : IDisposable
{
    /// <summary>
    /// How long a resolved identity is trusted before it is looked up again. Long enough that a
    /// chatty hook costs one call an hour per repository, short enough that a second rename — or a
    /// credential that has since been connected — heals on its own without a restart.
    /// </summary>
    public static readonly TimeSpan Ttl = TimeSpan.FromHours(1);

    /// <summary>One cached answer plus WHEN it was established — stored together so the TTL check
    /// and the value it governs are always the same fact.</summary>
    private sealed record Resolution(DateTimeOffset At, RepoIdentity? Identity);

    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly PromiseCache<string, Resolution> cache = new(StringComparer.OrdinalIgnoreCase);

    // Every in-flight lookup's upstream connection, released with this singleton (the container
    // disposes it). A lookup is a one-shot, so a handle normally leaves the registry the moment
    // its GitHub round-trip settles; what this owns is the one that has NOT settled when the host
    // goes down — its credential read and pool leaf are unsubscribed rather than left to complete
    // against a disposed container, and a Resolve() after that is refused rather than parked.
    private readonly CompositeDisposable lookups = new();

    // One lane for every connection this registry owns, so its disposal delivers their release
    // terminals in order rather than concurrently (see ReleaseLane).
    private readonly ReleaseLane releaseLane = new();

    /// <summary>
    /// How many GitHub lookups this resolver has actually performed. Diagnostics only — a test uses
    /// it to prove the cache serves repeat callers without a second call, and that an EXPIRED entry
    /// costs a fresh one.
    /// </summary>
    public int LookupCount => lookupCount;

    private int lookupCount;

    /// <summary>
    /// The canonical identity of <paramref name="repositoryUrl"/>, or <see langword="null"/> when it
    /// cannot be established (unreachable with the identities available, or the url is unparseable).
    ///
    /// <para><paramref name="userId"/> is the identity to read with — the sync config's creator, i.e.
    /// the account that already syncs this repository and can therefore see it even when it is
    /// private. It falls back to the GitHub App installation, then to anonymous. Only the FIRST
    /// caller within a TTL window supplies it: the answer is a property of the repository, not of the
    /// asker, so it is cached per repository. A resolution that failed under a weak identity is
    /// retried after the TTL, which is when a better one gets its turn.</para>
    /// </summary>
    /// <param name="repositoryUrl">The url as stored (any name the repository has ever had).</param>
    /// <param name="userId">Identity to read with; null/empty = App, then anonymous.</param>
    /// <returns>The canonical identity, or null when unknown. Never faults.</returns>
    public IObservable<RepoIdentity?> Resolve(string repositoryUrl, string? userId)
    {
        if (Parse(repositoryUrl) is not { } stored)
            return Observable.Return<RepoIdentity?>(null);

        var key = stored.ToString();
        return Observable.Defer(() => cache.GetOrAdd(key, _ => Lookup(repositoryUrl, userId)))
            .SelectMany(cached => clock.GetUtcNow() - cached.At < Ttl
                ? Observable.Return(cached.Identity)
                // Expired. Forget it and build a genuinely NEW attempt. Two callers can race here
                // and both invalidate; the loser's cost is one duplicate lookup, which is the
                // acceptable outcome — a permanently stale name is not.
                : Observable.Defer(() =>
                {
                    cache.Invalidate(key);
                    return cache.GetOrAdd(key, _ => Lookup(repositoryUrl, userId));
                }).Select(fresh => fresh.Identity))
            .Take(1);
    }

    /// <summary>One real GitHub lookup, stamped with the time it settled and shared by every
    /// concurrent caller (<c>Replay(1)</c> connected once, owned by this resolver — the promise
    /// runs once and dies with the resolver).</summary>
    private IObservable<Resolution> Lookup(string repositoryUrl, string? userId) =>
        ResolveToken(userId, repositoryUrl)
            .Do(_ => Interlocked.Increment(ref lookupCount))
            .SelectMany(token => repoClient.GetCanonicalRepository(repositoryUrl, token))
            .Select(id => id is { IsComplete: true } ? id : null)
            .Catch((Exception ex) =>
            {
                // 🚨 Not a swallow: this resolution is a diagnostic FALLBACK, and its failure is
                // reported by the caller's zero-match warning, which names both sides. Faulting here
                // would turn "we could not confirm a rename" into a failed webhook delivery, and
                // GitHub would redeliver it — a retry storm over a lookup that will fail
                // identically. The unknown is cached for one TTL, then retried.
                logger?.LogInformation(ex,
                    "Could not resolve the canonical identity of {Repo} (as {User}). A rename of this "
                    + "repository cannot be detected until this succeeds.",
                    repositoryUrl, string.IsNullOrEmpty(userId) ? "(app/anonymous)" : userId);
                return Observable.Return<RepoIdentity?>(null);
            })
            .Select(id => new Resolution(clock.GetUtcNow(), id))
            .Replay(1)
            .AutoConnectOwnedBy(lookups, releaseLane, nameof(GitHubRepoIdentityResolver));

    /// <summary>
    /// Whether GitHub reports <paramref name="repositoryUrl"/> as ARCHIVED, read with the same
    /// identities as <see cref="Resolve"/> (the given user's credential, the repository's declared
    /// credential, the App installation, anonymous). Not cached: the one caller asks once per held
    /// package per update pass, which is rare by construction.
    /// </summary>
    /// <param name="repositoryUrl">The repository url.</param>
    /// <param name="userId">Identity to read with; null/empty = App, then anonymous.</param>
    /// <returns>true archived, false live, null unknown. Never faults.</returns>
    public IObservable<bool?> IsArchived(string repositoryUrl, string? userId)
        => Parse(repositoryUrl) is null
            ? Observable.Return<bool?>(null)
            : ResolveToken(userId, repositoryUrl)
                .Take(1)
                .SelectMany(token => repoClient.IsArchived(repositoryUrl, token))
                .Take(1)
                .DefaultIfEmpty(null)
                .Catch((Exception ex) =>
                {
                    logger?.LogInformation(ex,
                        "Could not establish whether {Repo} is archived (as {User}).",
                        repositoryUrl, string.IsNullOrEmpty(userId) ? "(app/anonymous)" : userId);
                    return Observable.Return<bool?>(null);
                });

    /// <summary>Releases every lookup still in flight; a <see cref="Resolve"/> after this is refused.</summary>
    public void Dispose() => lookups.Dispose();

    /// <summary>
    /// Parses a stored repository url to its <c>owner/repo</c> identity, or null when it cannot be
    /// parsed at all (an empty or malformed configuration value).
    ///
    /// <para>🚨 <b>Only <c>{host}/{owner}/{repo}</c> has a GitHub identity.</b> An http(s) url whose
    /// path is deeper than two segments names another hosting service's layout (Azure Repos'
    /// <c>https://dev.azure.com/{org}/{project}/_git/{repo}</c>, a GitLab subgroup, …) and answers
    /// null: read positionally it would yield <c>{org}/{project}</c> — the name of some GitHub
    /// repository, whose push webhook would then import into that source. Every caller treats null
    /// as "no GitHub repository here": the webhook, the branch reconcile and the sealed-publication
    /// reconcile skip the source, and its inbound sync is on demand. The rule is structural, so it
    /// needs no knowledge of which hosting providers are registered.</para>
    ///
    /// <para>🚨 <b>…and only on GitHub's own host</b> (#8952). The GitHub client talks to
    /// <c>api.github.com</c> and to nothing else, so an absolute url on any other host
    /// (<c>https://git.example/acme/content</c>, a plain git remote or a URL a contributed hosting
    /// provider claims) has no GitHub identity, even with exactly two path segments: read
    /// positionally it would be <c>acme/content</c>, and a push to <c>github.com/acme/content</c>
    /// would import into it. The <c>owner/repo</c> shorthand (no scheme) still parses.</para>
    /// </summary>
    /// <param name="repositoryUrl">The url to parse.</param>
    /// <returns>The identity, or null.</returns>
    public static RepoIdentity? Parse(string? repositoryUrl)
    {
        if (string.IsNullOrWhiteSpace(repositoryUrl) || IsDeeperThanOwnerAndRepo(repositoryUrl)
            || IsOffGitHub(repositoryUrl))
            return null;
        try
        {
            var (owner, repo) = OctokitGitHubRepoClient.ParseRepoUrl(repositoryUrl);
            var identity = new RepoIdentity(owner, repo);
            return identity.IsComplete ? identity : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (UriFormatException)
        {
            return null;
        }
    }

    /// <summary>The host the GitHub client reaches, in a repository url.</summary>
    public const string GitHubHost = "github.com";

    /// <summary>True for an absolute url whose host is not <see cref="GitHubHost"/> (or its
    /// <c>www.</c> alias) — a repository the GitHub client never reaches.</summary>
    private static bool IsOffGitHub(string repositoryUrl)
        => repositoryUrl.Contains("://", StringComparison.Ordinal)
           && (!Uri.TryCreate(repositoryUrl.Trim(), UriKind.Absolute, out var uri)
               || !(string.Equals(uri.Host, GitHubHost, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(uri.Host, "www." + GitHubHost, StringComparison.OrdinalIgnoreCase)));

    /// <summary>True for an http(s) url whose path has more than the two segments
    /// <c>{owner}/{repo}</c> — a layout that is not a GitHub repository's.</summary>
    private static bool IsDeeperThanOwnerAndRepo(string repositoryUrl)
        => Uri.TryCreate(repositoryUrl.Trim(), UriKind.Absolute, out var uri)
           && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
           && uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).Length > 2;

    /// <summary>
    /// The token to read with: the user's connected credential, else the GitHub App installation,
    /// else anonymous (empty). Mirrors <c>GitHubSyncService.ResolveAuth</c> except that "no identity
    /// at all" is not an error here — an anonymous read still resolves a PUBLIC repository, and a
    /// private one degrades to the loud zero-match the caller already reports.
    /// </summary>
    private IObservable<string> ResolveToken(string? userId, string repositoryUrl)
    {
        var user = string.IsNullOrEmpty(userId) || userId == WellKnownUsers.System ? null : userId;
        var fromUser = user is null
            ? Observable.Return<GitHubCredential?>(null)
            : credentials.Get(user).Take(1);
        return fromUser.SelectMany(cred =>
            cred?.AccessToken is { Length: > 0 } token
                ? Observable.Return(token)
                // The repository's own declared credential before the instance's installation: a
                // repository in another organisation is invisible to the latter. A declared
                // credential that cannot be produced faults, and Lookup reports it as the unknown
                // it is — never an anonymous read in its place.
                // Reactive per repository: a cold replica never skips a declaration.
                : SourceCredentials is { } sourceCredentials
                    ? sourceCredentials.TokenOrDefault(repositoryUrl, DefaultToken)
                    : DefaultToken());

        IObservable<string> DefaultToken() => appTokens is not null
            ? appTokens.GetInstallationTokenOrAnonymous()
            : Observable.Return(string.Empty);
    }

    /// <summary>
    /// The per-source credential declarations (<see cref="GitSourceCredentials"/>), when the host
    /// registers them. A property rather than a constructor parameter so the constructor a module
    /// was compiled against keeps its exact signature.
    /// </summary>
    public GitSourceCredentials? SourceCredentials { get; init; }
}
