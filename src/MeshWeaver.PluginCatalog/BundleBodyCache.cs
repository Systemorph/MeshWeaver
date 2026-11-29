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

    /// <summary>The held body for <paramref name="url"/>, or null if it cannot be read.</summary>
    public async Task<byte[]?> ReadBody(string url, CancellationToken ct)
    {
        try
        {
            var path = BodyPath(url);
            var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow); // recency for the prune
            return bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Keeps <paramref name="body"/> under <paramref name="etag"/>; a fault only loses the saving.</summary>
    public async Task Keep(string url, string etag, byte[] body, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var temp = Path.Combine(directory, $"{Key(url)}.{Guid.NewGuid():N}.tmp");
            await File.WriteAllBytesAsync(temp, body, ct).ConfigureAwait(false);
            File.Delete(TagPath(url));
            File.Move(temp, BodyPath(url), overwrite: true);
            await File.WriteAllTextAsync(TagPath(url), etag, ct).ConfigureAwait(false);
            Prune();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void Prune()
    {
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
