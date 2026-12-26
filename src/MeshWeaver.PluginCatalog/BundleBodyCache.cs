using System.Security.Cryptography;
using System.Text;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// The bundle bytes a consumer already downloaded, kept beside the strong <c>ETag</c> the registry
/// stated for them, so the next fetch of the same URL can ask <c>If-None-Match</c> and take a
/// <c>304 Not Modified</c> instead of the archive (the registry's bundle route was measured at
/// p50 2.0 s / p95 7.6 s, up to 64 MB per fetch, each bundle fetched ~26 times in 3 h).
///
/// <para>The key is the request URL — plugin, version, framework identity, architecture and line —
/// never the credential. A body is written before its tag and the tag removed first on replace, so
/// a tag never names bytes it does not describe. Any fault in here costs only the saving, never the
/// download: the caller falls back to an unconditional fetch.</para>
/// </summary>
internal sealed class BundleBodyCache(string directory, long maxBytes)
{
    /// <summary>Configuration key for the directory downloaded bundles are kept in.</summary>
    public const string DirectoryConfigKey = "PluginBundles:ClientCacheDirectory";

    /// <summary>1 GiB: bundles are replaced per version, and old ones are pruned oldest-first.</summary>
    public const long DefaultMaxBytes = 1L * 1024 * 1024 * 1024;

    private string BodyPath(string url) => Path.Combine(directory, Key(url) + ".nupkg");

    private string TagPath(string url) => Path.Combine(directory, Key(url) + ".etag");

    private static string Key(string url) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..32].ToLowerInvariant();

    /// <summary>The tag to present for <paramref name="url"/>, or null when no matching body is held.</summary>
    public string? HeldTag(string url)
    {
        try
        {
            if (!File.Exists(BodyPath(url)) || !File.Exists(TagPath(url))) return null;
            var tag = File.ReadAllText(TagPath(url)).Trim();
            return tag.Length > 0 ? tag : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The held body for <paramref name="url"/>, open on disk, or null if it cannot be read. A
    /// body replaced or pruned while it is open stays readable: replacing renames a new file in.</summary>
    public SpooledBundle? OpenBody(string url)
    {
        try
        {
            var path = BodyPath(url);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow); // recency for the prune
            return SpooledBundle.OpenKept(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Keeps <paramref name="body"/> under <paramref name="etag"/>; a fault only loses the saving.</summary>
    public async Task Keep(string url, string etag, Stream body, CancellationToken ct)
    {
        string? temp = null;
        try
        {
            Directory.CreateDirectory(directory);
            temp = Path.Combine(directory, $"{Key(url)}.{Guid.NewGuid():N}.tmp");
            await using (var kept = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             bufferSize: 81920, FileOptions.Asynchronous))
                await body.CopyToAsync(kept, ct).ConfigureAwait(false);
            File.Delete(TagPath(url));
            File.Move(temp, BodyPath(url), overwrite: true);
            temp = null;
            await File.WriteAllTextAsync(TagPath(url), etag, ct).ConfigureAwait(false);
            // Off the download's thread: it enumerates and deletes synchronously.
            await Task.Run(Prune, CancellationToken.None).ConfigureAwait(false);
        }
        // The archive was already fetched: a cache fault, or the caller cancelling during the
        // write, loses the saving and nothing else. The orphaned tag of a half-kept entry is
        // harmless (a tag without a matching body is never presented) and is swept by Prune.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            if (temp is not null)
                try { File.Delete(temp); } catch (IOException) { }
        }
    }

    private void Prune()
    {
        var stale = DateTime.UtcNow.AddHours(-1);
        foreach (var abandoned in new DirectoryInfo(directory).EnumerateFiles("*.tmp"))
        {
            if (abandoned.LastWriteTimeUtc >= stale) continue;
            try { abandoned.Delete(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        var bodies = new DirectoryInfo(directory).EnumerateFiles("*.nupkg")
            .OrderByDescending(f => f.LastWriteTimeUtc).ToList();
        var total = 0L;
        foreach (var file in bodies)
        {
            total += file.Length;
            if (total <= maxBytes) continue;
            try
            {
                file.Delete();
                File.Delete(Path.ChangeExtension(file.FullName, ".etag"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
