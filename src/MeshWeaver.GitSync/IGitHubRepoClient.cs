using System.Reactive.Linq;

namespace MeshWeaver.GitSync;

/// <summary>
/// The seam over the GitHub repository API used by <see cref="GitHubSyncService"/>.
/// The production implementation (<see cref="OctokitGitHubRepoClient"/>) talks to
/// GitHub's REST API (a thin <see cref="HttpClient"/> transport) with every call routed through
/// <see cref="MeshWeaver.Mesh.Threading.IIoPool"/>; tests substitute an in-memory
/// fake so the full export/import loop runs offline and deterministically.
///
/// <para>Every method returns a cold <see cref="IObservable{T}"/> — the work runs on
/// Subscribe, never on call. No <c>async</c>/<c>await</c>/<c>Task</c> escapes this
/// boundary: the implementation bridges every HTTP <c>…Async</c> leaf through
/// the I/O pool.</para>
/// </summary>
public interface IGitHubRepoClient
{
    /// <summary>
    /// Mirrors <see cref="GitHubPushRequest.Files"/> into the repository as a single
    /// commit (blobs → tree → commit → update ref), creating the repo private if
    /// missing. Emits the resulting commit SHA. This IS the "commit" operation —
    /// a sync is a commit.
    /// </summary>
    IObservable<GitHubPushResult> Push(GitHubPushRequest request);

    /// <summary>
    /// Reads every file under <paramref name="subdirectory"/> at the given
    /// <paramref name="commitish"/> (a branch name OR a commit SHA) — commit →
    /// recursive tree → blob per file — and emits them as text, along with the
    /// resolved commit SHA. Used by both the import-into-a-new-Space flow, the
    /// "re-import at a chosen commit" flow, and "update to latest" (re-fetch the
    /// branch HEAD).
    /// </summary>
    IObservable<RepoSnapshot> Fetch(
        string repositoryUrl, string commitish, string? subdirectory, string accessToken);

    /// <summary>
    /// Filtered fetch: like <see cref="Fetch(string, string, string?, string)"/> but downloads ONLY
    /// the blobs whose subdirectory-relative path satisfies <paramref name="pathFilter"/> — e.g.
    /// every package's <c>*/index.json</c> manifest without pulling the rest of the repo. The
    /// default implementation fetches everything and filters afterwards (correct on any
    /// implementation); <see cref="OctokitGitHubRepoClient"/> overrides it to filter the tree
    /// BEFORE the per-blob reads, so a manifest scan of a large repo costs a handful of calls.
    /// </summary>
    IObservable<RepoSnapshot> Fetch(
        string repositoryUrl, string commitish, string? subdirectory, string accessToken,
        Func<string, bool> pathFilter)
    {
        ArgumentNullException.ThrowIfNull(pathFilter);
        return Fetch(repositoryUrl, commitish, subdirectory, accessToken)
            .Select(snapshot => new RepoSnapshot(
                    snapshot.CommitSha,
                    snapshot.Files.Where(f => pathFilter(f.Path)).ToArray())
                // Filtering narrows WHICH files are returned; it can never make a partial listing
                // whole, so the completeness verdict is carried, never re-derived.
                { ListingIsComplete = snapshot.ListingIsComplete });
    }

    /// <summary>
    /// The commit SHA a commitish currently resolves to — ONE cheap API call, no tree read, no blob
    /// reads. This is the git-history change counter: poll it and re-fetch only when it moved past
    /// the SHA you already processed (deletions included — the snapshot at the new SHA is the full
    /// truth). The default implementation falls back to a full fetch's SHA (correct, not cheap);
    /// <see cref="OctokitGitHubRepoClient"/> overrides it with the single ref/commit lookup.
    /// </summary>
    IObservable<string> GetHeadSha(string repositoryUrl, string commitish, string accessToken)
        => Fetch(repositoryUrl, commitish, null, accessToken).Select(snapshot => snapshot.CommitSha);

    /// <summary>
    /// The <paramref name="subdirectory"/>-relative file paths that changed between
    /// <paramref name="baseSha"/> and <paramref name="headSha"/> (added + modified + removed +
    /// renamed) — the <c>git diff</c> that lets an import touch ONLY what actually changed since the
    /// last successful sync instead of re-materialising the whole partition. Paths are made relative
    /// to <paramref name="subdirectory"/> exactly like <see cref="Fetch(string,string,string?,string)"/>'s
    /// files; changes OUTSIDE the subdirectory are excluded.
    ///
    /// <para>🚨 Returns <see langword="null"/> when the diff cannot be computed RELIABLY — the base is
    /// not an ancestor of the head (a force-push / history rewrite), or the compare call errored. A
    /// null answer means "diff unknown → the caller MUST full-import"; it must NEVER be read as
    /// "nothing changed". The default implementation returns null (no diff support → always
    /// full-import — the safe fallback); <see cref="OctokitGitHubRepoClient"/> overrides it with the
    /// GitHub compare API.</para>
    /// </summary>
    IObservable<IReadOnlyList<string>?> GetChangedPaths(
        string repositoryUrl, string baseSha, string headSha, string? subdirectory, string accessToken)
        => Observable.Return<IReadOnlyList<string>?>(null);

    /// <summary>
    /// Whether commit <paramref name="ancestorSha"/> is <paramref name="descendantRef"/> itself or
    /// one of its ancestors — i.e. whether that commit was ever PUBLISHED on that ref, as opposed to
    /// a commit that exists in the repository only on another branch (an open pull request's head).
    ///
    /// <para>A plugin registry honours a consumer's snapshot token only when this answers
    /// <see langword="true"/> (MeshWeaver#6718): the token pins the delta of an incremental install
    /// to the commit its manifest was read at, and must never become a way to read a package's
    /// folder at an unpublished commit.</para>
    ///
    /// <para>🚨 Answers <see langword="false"/> whenever ancestry cannot be ESTABLISHED — the
    /// default implementation (no ancestry support), an unknown sha, a failed call. False is the
    /// safe answer: the registry then serves its configured ref, and the consumer refuses the
    /// mismatched snapshot and installs in full.</para>
    /// </summary>
    /// <param name="repositoryUrl">The repository.</param>
    /// <param name="ancestorSha">The full commit sha to test.</param>
    /// <param name="descendantRef">The ref it must be reachable from (a branch, <c>HEAD</c>, a sha).</param>
    /// <param name="accessToken">The token to read the repository with; empty for anonymous.</param>
    /// <returns>One value: whether the ancestry was established.</returns>
    IObservable<bool> IsAncestor(
        string repositoryUrl, string ancestorSha, string descendantRef, string accessToken)
        => Observable.Return(false);

    /// <summary>
    /// The commits in the history of <paramref name="headSha"/> that changed
    /// <paramref name="filePath"/>, newest first — at most one page of them. An import asks it for a
    /// package's floor witness, which only the commits that stamp a floor change (MeshWeaver#10258).
    ///
    /// <para>The default implementation answers an empty list: a provider that cannot ask offers no
    /// older commit, and the import holds as before.</para>
    /// </summary>
    /// <param name="repositoryUrl">The repository.</param>
    /// <param name="filePath">The repo-relative path, slash-separated.</param>
    /// <param name="headSha">The commit whose history is listed.</param>
    /// <param name="accessToken">The token to read the repository with; empty for anonymous.</param>
    /// <returns>One value: the commit shas. Faults when the provider's answer is an error.</returns>
    IObservable<IReadOnlyList<string>> ListCommitsTouching(
        string repositoryUrl, string filePath, string headSha, string accessToken)
        => Observable.Return<IReadOnlyList<string>>([]);

    /// <summary>
    /// The repository's CANONICAL identity as GitHub reports it right now — the answer to
    /// "which repository is this url actually pointing at today".
    ///
    /// <para>🚨 <b>A GitHub repository can be RENAMED, and every stored url keeps working.</b> The
    /// old name 301-redirects to the new one, so git, <c>gh</c> and the REST API all carry on as if
    /// nothing happened — while a stored <c>owner/repo</c> string silently stops matching the name
    /// the repository now announces itself under (a webhook payload always carries the CURRENT
    /// name). That is issue #1856: <c>Systemorph/education</c> → <c>Systemorph/MeshWeaver.Education</c>
    /// left ten Spaces un-synced for four days while every delivery reported success.</para>
    ///
    /// <para>Emits <see langword="null"/> when the identity cannot be established — the repository
    /// is unreachable with the supplied token, gone, or the implementation has no way to ask. Null
    /// is "unknown", never "no such repository": a caller must fall back to whatever it knew, never
    /// treat it as a negative answer. The default implementation returns null, so an implementation
    /// that cannot ask degrades to plain string comparison rather than pretending to have
    /// resolved.</para>
    /// </summary>
    /// <param name="repositoryUrl">The repository url to resolve (any name it has ever had).</param>
    /// <param name="accessToken">Token to read with; empty = anonymous (public repositories only).</param>
    /// <returns>The canonical owner/repo, or null when it cannot be established.</returns>
    IObservable<RepoIdentity?> GetCanonicalRepository(string repositoryUrl, string accessToken)
        => Observable.Return<RepoIdentity?>(null);

    /// <summary>
    /// Whether GitHub reports the repository as ARCHIVED — read-only for good, so nothing will ever
    /// be published from it again. The evidence the package update lane needs before it moves a
    /// partition's sync source off a repository a package has left
    /// (<c>Doc/Architecture/SyncSourceFollowsPublication</c>).
    ///
    /// <para>Emits <see langword="null"/> when it cannot be established (unreachable with this
    /// token, a transport fault, a provider that cannot ask). Null is "unknown", never "not
    /// archived": the caller must treat it as no evidence at all. The default implementation
    /// answers null.</para>
    /// </summary>
    /// <param name="repositoryUrl">The repository url.</param>
    /// <param name="accessToken">Token to read with; empty = anonymous (public repositories only).</param>
    /// <returns>true archived, false live, null unknown. Never faults.</returns>
    IObservable<bool?> IsArchived(string repositoryUrl, string accessToken)
        => Observable.Return<bool?>(null);

    /// <summary>
    /// The text of ONE file at <paramref name="commitish"/>, read with <paramref name="accessToken"/>
    /// — what the NodeType page's <c>Code</c> area shows a reader (MeshWeaver: "the Code page shows
    /// the file from GitHub"). The token is the READER's own connected credential there, so the read
    /// answers exactly what that person may see on GitHub.
    ///
    /// <para>Faults with the typed <see cref="GitHubApiException"/> GitHub's answer maps to — 401
    /// <see cref="GitHubAuthorizationException"/>, 403 <see cref="GitHubForbiddenException"/>, 404
    /// <see cref="GitHubNotFoundException"/> (also GitHub's answer for a private repository the token
    /// cannot see) — so a caller can tell "sign in" from "it failed". The default implementation
    /// faults with <see cref="NotSupportedException"/>: an implementer that cannot read single files
    /// is never mistaken for one that found the file empty.</para>
    /// </summary>
    /// <param name="repositoryUrl">The repository.</param>
    /// <param name="filePath">The repo-relative path, slash-separated.</param>
    /// <param name="commitish">A commit sha, branch or tag.</param>
    /// <param name="accessToken">The token to read with; empty = anonymous (public repositories only).</param>
    /// <returns>One emission: the file's text (UTF-8).</returns>
    IObservable<string> GetFileText(string repositoryUrl, string filePath, string commitish, string accessToken)
        => Observable.Throw<string>(new NotSupportedException(
            $"{GetType().Name} cannot read a single file ({filePath})."));

    /// <summary>
    /// Creates <see cref="GitHubCreateBranchRequest.NewBranch"/> from
    /// <see cref="GitHubCreateBranchRequest.BaseRef"/> (resolving the base ref to its
    /// commit SHA first), and emits the new branch + the SHA it points at. Surfaces a
    /// clear error if the base ref does not exist.
    /// </summary>
    IObservable<GitHubBranchResult> CreateBranch(GitHubCreateBranchRequest request);

    /// <summary>
    /// Opens a pull request <see cref="GitHubOpenPullRequestRequest.HeadBranch"/> →
    /// <see cref="GitHubOpenPullRequestRequest.BaseBranch"/> with the given title + body,
    /// and emits its number, html_url, and state.
    /// </summary>
    IObservable<GitHubPullRequestInfo> OpenPullRequest(GitHubOpenPullRequestRequest request);

    /// <summary>
    /// Reads the current state of pull request <paramref name="number"/> from GitHub
    /// (open / closed / merged) — for status sync onto the PullRequest node.
    /// </summary>
    IObservable<GitHubPullRequestInfo> GetPullRequestStatus(
        string repositoryUrl, int number, string accessToken);

    // ── Issues ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Lists the repository's issues (pull requests excluded — GitHub returns PRs from the
    /// issues endpoint), optionally filtered to <paramref name="state"/> (null = all states).
    /// One <see cref="GitHubIssue"/> per issue, WITHOUT comments (a list read).
    /// </summary>
    IObservable<IReadOnlyList<GitHubIssue>> ListIssues(
        string repositoryUrl, GitHubIssueState? state, string accessToken);

    /// <summary>
    /// Reads a single issue plus its comments — the detailed read used to hydrate the
    /// <c>{spacePath}/_Issue/{number}</c> node's full content.
    /// </summary>
    IObservable<GitHubIssue> GetIssue(string repositoryUrl, int number, string accessToken);

    /// <summary>
    /// The issue's live state at its CURRENT home — following a transfer — WITHOUT its comments.
    /// Emits <c>null</c> when the number names no issue at all.
    /// </summary>
    /// <remarks>
    /// 🚨 <b>Use this for a state question; use <see cref="GetIssue"/> only when the comments are
    /// the point.</b> A caller that needs <c>State</c>/<c>ClosedAt</c> — the log-incident filer's
    /// reopen decision is the whole of its need — pays one request instead of two and, more
    /// importantly, still gets an answer for a TRANSFERRED issue, whose comments sub-resource 404s
    /// while the issue itself redirects and answers 200 (Systemorph/MeshWeaver#4629).
    ///
    /// <para>The default implementation delegates to <see cref="GetIssue"/>, so no implementer is
    /// obliged to do anything: a client that cannot distinguish the two reads keeps its old
    /// behaviour, and only the GitHub REST client overrides it with the cheaper, redirect-tolerant
    /// call.</para>
    /// </remarks>
    IObservable<GitHubIssue?> FindIssueState(string repositoryUrl, int number, string accessToken)
        => GetIssue(repositoryUrl, number, accessToken).Select(issue => (GitHubIssue?)issue);

    /// <summary>Opens a new issue on GitHub and emits the created issue (with its assigned number).</summary>
    IObservable<GitHubIssue> CreateIssue(GitHubCreateIssueRequest request);

    /// <summary>Posts a comment on issue <paramref name="number"/> and emits the created comment.</summary>
    IObservable<GitHubIssueComment> CommentIssue(
        string repositoryUrl, int number, string body, string accessToken);

    /// <summary>
    /// Opens or closes issue <paramref name="number"/> and emits the updated issue. Used to
    /// <b>reopen</b> a closed issue when its cause recurs, so a regression re-surfaces on the
    /// original ticket instead of quietly recurring underneath a closed one.
    /// </summary>
    IObservable<GitHubIssue> SetIssueState(
        string repositoryUrl, int number, GitHubIssueState state, string accessToken);

    // ── Pull requests (richer) ────────────────────────────────────────────────

    /// <summary>
    /// Lists the repository's pull requests, optionally filtered to <paramref name="state"/>
    /// (null = all states). One compact <see cref="GitHubPullRequestSummary"/> per PR.
    /// </summary>
    IObservable<IReadOnlyList<GitHubPullRequestSummary>> ListPullRequests(
        string repositoryUrl, PullRequestStatus? state, string accessToken);

    /// <summary>
    /// Reads a pull request's live detail — mergeability, a CI-checks roll-up (over the head
    /// commit) and a reviews roll-up (latest decision per reviewer). Delegated, never stored.
    /// </summary>
    IObservable<GitHubPullRequestDetail> GetPullRequestDetail(
        string repositoryUrl, int number, string accessToken);

    /// <summary>Posts a comment on pull request <paramref name="number"/> (a PR is an issue) and emits it.</summary>
    IObservable<GitHubIssueComment> CommentPullRequest(
        string repositoryUrl, int number, string body, string accessToken);

    /// <summary>Merges an open pull request with the requested strategy; emits the merge outcome.</summary>
    IObservable<GitHubMergeResult> MergePullRequest(GitHubMergePullRequestRequest request);
}

/// <summary>A point-in-time snapshot of a repo subtree — the resolved commit SHA + its files.</summary>
public record RepoSnapshot(string CommitSha, IReadOnlyList<RepoFile> Files)
{
    /// <summary>
    /// Whether <see cref="Files"/> is the COMPLETE listing at <see cref="CommitSha"/>, or only as
    /// much of it as the reader could get. <c>false</c> means the answer is INDETERMINATE — a file
    /// missing here is not evidence that the repository does not carry it.
    ///
    /// <para>🚨 GitHub answers HTTP 200 with a PARTIAL list when a recursive tree exceeds its
    /// response cap, flagging it only with <c>truncated: true</c> in the body (issue #3589). Read as
    /// a complete answer, that partial list makes every omitted file look deleted, and a
    /// <see cref="MeshWeaver.Mesh.PartitionSyncMode.FullReplace"/> import mirrors the corresponding
    /// mesh nodes away. This flag carries the indeterminacy to the importer, which then prunes
    /// nothing rather than deleting on an unread answer — the same shape
    /// <see cref="IGitHubRepoClient.GetChangedPaths"/> already uses for a truncated <em>compare</em>
    /// (null = "diff unknown → full import", never "nothing changed").</para>
    ///
    /// <para>Defaults to <c>true</c>: a snapshot built from a full clone or a local directory cannot
    /// be partial, so only the remote tree reader has anything to declare.</para>
    /// </summary>
    public bool ListingIsComplete { get; init; } = true;
}

/// <summary>
/// A repository's identity as <c>owner</c> + <c>repo</c> — the pair every stored url and every
/// webhook payload is reduced to before they are compared.
/// </summary>
/// <param name="Owner">The owning user/organisation login.</param>
/// <param name="Repo">The repository name.</param>
public sealed record RepoIdentity(string Owner, string Repo)
{
    /// <summary>True when both halves are non-empty — an identity that can meaningfully match.</summary>
    public bool IsComplete => Owner.Length > 0 && Repo.Length > 0;

    /// <summary>
    /// Whether two identities name the same repository. Case-insensitive because GitHub treats
    /// owner and repository names case-insensitively (<c>Systemorph/education</c> and
    /// <c>Systemorph/Education</c> are one repository); an incomplete identity never matches.
    /// </summary>
    /// <param name="other">The identity to compare against.</param>
    /// <returns>True when both are complete and name the same repository.</returns>
    public bool Matches(RepoIdentity? other)
        => other is not null && IsComplete && other.IsComplete
           && string.Equals(Owner, other.Owner, StringComparison.OrdinalIgnoreCase)
           && string.Equals(Repo, other.Repo, StringComparison.OrdinalIgnoreCase);

    /// <summary>The canonical <c>owner/repo</c> rendering — log copy and cache key.</summary>
    /// <returns><c>owner/repo</c>.</returns>
    public override string ToString() => $"{Owner}/{Repo}";

    /// <summary>The canonical <c>https://github.com/owner/repo</c> url for this identity.</summary>
    public string Url => $"https://github.com/{Owner}/{Repo}";
}
