using System.Reactive.Linq;
using System.Text.Json;
using MeshWeaver.GitSync;
using Microsoft.Extensions.Logging;
using MeshWeaver.Messaging;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// An <see cref="IPackageSource"/> backed by a LOCAL git repository, read at a chosen commit/branch
/// through the <c>git</c> CLI (<see cref="GitCli"/> → the Process <c>IIoPool</c>). This is the
/// "pick a git commit + folder" primitive with ZERO NuGet dependency: it never clones or hits a
/// package feed — it runs <c>git ls-tree</c> / <c>git show</c> against an on-disk repo. A
/// GitHub-fetch source (reusing GitSync's repo client) can slot in behind <see cref="IPackageSource"/>
/// later without changing the installer.
/// </summary>
public sealed class GitPackageSource(GitCli git, string repoPath, string subdir = "", ILogger? logger = null)
    : IPackageSource
{
    private const string ManifestFile = "package.json";
    private static readonly JsonSerializerOptions ManifestJson = new(JsonSerializerDefaults.Web);

    // Package folders live at the repo root, or under `subdir/` when configured. git ls-tree emits
    // FULL repo-relative folder paths either way (e.g. "welcome-note" or "catalog/welcome-note"),
    // which become the package's SourceFolder — so FetchPackageFiles needs no special-casing.
    private string[] ListArgs(string gitRef) =>
        string.IsNullOrEmpty(subdir)
            ? ["ls-tree", "-d", "--name-only", gitRef]
            : ["ls-tree", "-d", "--name-only", gitRef, "--", $"{subdir.TrimEnd('/')}/"];

    /// <inheritdoc />
    public IObservable<IReadOnlyList<PackageManifest>> ListPackages(string gitRef) =>
        git.Run(repoPath, ListArgs(gitRef))
            .SelectMany(res =>
            {
                if (res.ExitCode != 0)
                    return Observable.Throw<IReadOnlyList<PackageManifest>>(
                        new InvalidOperationException($"git ls-tree failed ({res.ExitCode}): {res.StdErr}"));
                var folders = SplitLines(res.StdOut);
                if (folders.Length == 0)
                    return Observable.Return<IReadOnlyList<PackageManifest>>([]);
                return folders
                    .Select(folder => ReadManifest(gitRef, folder))
                    .MergeInline()
                    .Where(m => m is not null).Select(m => m!)
                    .ToList()
                    .Select(list => (IReadOnlyList<PackageManifest>)
                        list.OrderBy(m => m.Id, StringComparer.Ordinal).ToList());
            });

    /// <inheritdoc />
    /// <remarks>Resolves <paramref name="gitRef"/> to its commit FIRST and reads the files at that
    /// commit, so the files and the commit an install records cannot straddle a ref that moved
    /// between two reads (MeshWeaver#3848). A ref git cannot resolve reads as before, with no
    /// commit named.</remarks>
    IObservable<PackageFetch> IPackageSource.FetchPackage(
        PackageManifest package, string gitRef, IReadOnlyCollection<string>? paths) =>
        git.Run(repoPath, ["rev-parse", "--verify", $"{gitRef}^{{commit}}"])
            .SelectMany(res =>
            {
                var sha = res.ExitCode == 0 ? res.StdOut.Trim() : null;
                var commit = PackageFetch.IsCommitSha(sha) ? sha : null;
                return ((IPackageSource)this).FetchPackageFiles(package, commit ?? gitRef, paths)
                    .Select(files => new PackageFetch([.. files], commit));
            });

    /// <inheritdoc />
    /// <remarks><c>git merge-base --is-ancestor</c>: exit 0 exactly when <paramref name="commit"/>
    /// is reachable from <paramref name="gitRef"/>. Any other exit (not an ancestor, an unknown
    /// object) establishes nothing and answers false (MeshWeaver#6718).</remarks>
    IObservable<bool> IPackageSource.PublishesCommit(string commit, string gitRef) =>
        !PackageFetch.IsCommitSha(commit)
            ? Observable.Return(false)
            : git.Run(repoPath, ["merge-base", "--is-ancestor", commit, gitRef])
                .Select(res => res.ExitCode == 0);

    /// <inheritdoc />
    public IObservable<IReadOnlyList<PackageFile>> FetchPackageFiles(PackageManifest package, string gitRef)
    {
        var folder = package.SourceFolder ?? package.Id;
        return git.Run(repoPath, ["ls-tree", "-r", "--name-only", gitRef, "--", $"{folder}/"])
            .SelectMany(res =>
            {
                if (res.ExitCode != 0)
                    return Observable.Throw<IReadOnlyList<PackageFile>>(
                        new InvalidOperationException($"git ls-tree failed ({res.ExitCode}): {res.StdErr}"));
                var paths = SplitLines(res.StdOut);
                if (paths.Length == 0)
                    return Observable.Return<IReadOnlyList<PackageFile>>([]);
                return paths
                    .Select(p => ShowFile(gitRef, p).Select(c => c is null ? null : new PackageFile(p, c)))
                    .MergeInline()
                    .Where(f => f is not null).Select(f => f!)
                    .ToList()
                    .Select(list => (IReadOnlyList<PackageFile>)list);
            });
    }

    // Reads {folder}/package.json at the ref and deserializes it; null when the folder has no
    // manifest (→ not an installable package) or the manifest is invalid.
    private IObservable<PackageManifest?> ReadManifest(string gitRef, string folder) =>
        ShowFile(gitRef, $"{folder}/{ManifestFile}")
            .Select(content =>
            {
                if (content is null) return null;
                try
                {
                    var manifest = JsonSerializer.Deserialize<PackageManifest>(content, ManifestJson);
                    if (manifest is null || string.IsNullOrWhiteSpace(manifest.Id)) return null;
                    return manifest with { SourceFolder = folder };
                }
                catch (JsonException ex)
                {
                    logger?.LogWarning(ex, "Skipping folder {Folder}: invalid {Manifest}", folder, ManifestFile);
                    return null;
                }
            });

    // git show <ref>:<path> — the file's content at that ref, or null when the path is absent there.
    //
    // 🚨 TEXT ONLY: the bytes come back through the git CLI's stdout, decoded as a string, so a
    // binary blob is corrupt by the time it gets here — this source cannot publish a `content/**`
    // asset (issue #848). It is the LOCAL-CHECKOUT, package.json-format source (dev convenience);
    // both sources a registry actually serves from carry binaries properly, because they read
    // `RepoFile.Binary`: NodeRepoPackageSource (the node-native default, incl. the local-directory
    // fetch) and GitHubPackageSource. Making this one binary-safe needs a byte-capturing
    // `git cat-file` leaf on GitCli, not a change here.
    private IObservable<string?> ShowFile(string gitRef, string path) =>
        git.Run(repoPath, ["show", $"{gitRef}:{path}"])
            .Select(res => res.ExitCode == 0 ? res.StdOut : (string?)null);

    private static string[] SplitLines(string s) =>
        s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
