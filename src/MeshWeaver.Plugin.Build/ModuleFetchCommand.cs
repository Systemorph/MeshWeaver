using System.Diagnostics;
using System.Net;
using System.Text.Json;
using MeshWeaver.Plugin.Packaging;

namespace MeshWeaver.Plugin.Build;

/// <summary>
/// The <c>module-fetch</c> mode — the CONSUMING half of the release lane, and the mechanism that
/// lets a repo stop rebuilding its upstreams.
///
/// <para><b>Why this exists at all.</b> <c>Doc/Architecture/ReleaseGates</c> states the rule: a repo
/// builds only what it OWNS and consumes every dependency as a RELEASED ARTIFACT. Until now there
/// was no way to obey it — the availability gate could tell a build that its upstream had
/// published, but nothing could hand it the bytes, so every satellite cloned its upstream and let
/// the mesh Roslyn-compile it. That is a rebuild of someone else's release, it costs an ALC per
/// recompile, and it produces bytes nobody gated.</para>
///
/// <para><b>The mechanism belongs in the TECH, not in five repos' YAML.</b> A hand-rolled
/// <c>curl | unzip</c> per repo would drift, and it would skip the checks that make a fetch safe:
/// the registry is the only distributor (one credential model, one entitlement check), the bundle's
/// declared paths are validated before anything is written, and the package's own version is what
/// gets recorded. One implementation, called the same way everywhere:</para>
///
/// <code>
/// dotnet tool run meshweaver-plugin-build -- module-fetch Store \
///     --registry https://memex.meshweaver.cloud --key "$MW_INSTANCE_KEY" --out ./.upstreams
/// </code>
///
/// <para><b>The key is an INSTANCE key, not a repo credential.</b> A CI process registers with the
/// registry exactly as an installation does and presents its <c>mwi_</c> key here; what it may read
/// stays governed by that instance's grant. There is deliberately no GitHub token anywhere in this
/// path — a consumer of a release needs no access to the producer's SOURCE, which is the entire
/// point of publishing.</para>
/// </summary>
public static class ModuleFetchCommand
{
    /// <summary>The CLI verb.</summary>
    public const string Verb = "module-fetch";

    /// <summary>The registry's bundle routes. Stated here as the client's half of the contract the
    /// portal's <c>PluginBundleEndpoints.RoutePrefix</c> serves.</summary>
    private const string RoutePrefix = "/api/plugins/bundles";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record BundleRef(string? Plugin, string? Version, string? Url);

    private sealed record BundleIndex(string? FrameworkMvid, IReadOnlyList<BundleRef>? Bundles);

    /// <summary>How long the registry may send NOTHING — before its headers and between two chunks of
    /// the body alike — before the transfer is refused. The same 120 s the portal's client allows
    /// (<c>PluginBundleClient</c>), and like there a bound on silence, never on the total
    /// duration: a large bundle that keeps arriving is never cut off.</summary>
    public static readonly TimeSpan DefaultSilenceBudget = TimeSpan.FromSeconds(120);

    /// <summary>Runs the command; returns the process exit code.</summary>
    /// <param name="args">The arguments after the verb.</param>
    /// <param name="silenceBudget">Overrides <see cref="DefaultSilenceBudget"/>.</param>
    /// <param name="ct">Cancels the transfer.</param>
    public static async Task<int> RunAsync(
        string[] args, TimeSpan? silenceBudget = null, CancellationToken ct = default)
    {
        try
        {
            return await FetchAsync(args, silenceBudget ?? DefaultSilenceBudget, ct).ConfigureAwait(false);
        }
        catch (ModuleFetchException refused)
        {
            // The stage, the elapsed time and the byte counts are the message (#10187).
            Console.Error.WriteLine($"error: {refused.Message}");
            return 3;
        }
    }

    private static async Task<int> FetchAsync(string[] args, TimeSpan silenceBudget, CancellationToken ct)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            Console.WriteLine("""
                usage: meshweaver-plugin-build module-fetch <package> [options]

                  <package>                   the package id to fetch (e.g. Store, Edu)
                  --registry <url>            registry base URL (default: https://memex.meshweaver.cloud)
                  --key <mwi_…>               this build's INSTANCE key. Required — the bundle routes
                                              authenticate the caller as a registered instance, and
                                              what it may read is that instance's grant.
                  --out <dir>                 where to materialise the package tree
                                              (default: ./.upstreams). The package lands in
                                              <out>/<package>/.
                  --version <v>               the released version to fetch (default: whatever the
                                              registry's index currently serves for this package)
                  --key-env <NAME>            read the key from an environment variable instead, so
                                              it never appears in a process listing or a CI log

                Exit codes: 0 fetched · 2 bad usage · 3 the registry refused, stalled, served nothing or a corrupt payload ·
                            4 the bundle carried no node definitions
                """);
            return 0;
        }

        var package = args[0];
        var registry = "https://memex.meshweaver.cloud";
        var outputDirectory = Path.Combine(Environment.CurrentDirectory, ".upstreams");
        string? key = null;
        string? version = null;

        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--registry" when i + 1 < args.Length:
                    registry = args[++i].TrimEnd('/');
                    break;
                case "--key" when i + 1 < args.Length:
                    key = args[++i];
                    break;
                // 🚨 The preferred form in CI. A key passed as an argument is visible to every
                // other process on the agent (`ps`) and is echoed by any step that logs its own
                // command line; an env var is neither.
                case "--key-env" when i + 1 < args.Length:
                    key = Environment.GetEnvironmentVariable(args[++i]);
                    break;
                case "--out" when i + 1 < args.Length:
                    outputDirectory = Path.GetFullPath(args[++i]);
                    break;
                case "--version" when i + 1 < args.Length:
                    version = args[++i];
                    break;
                default:
                    Console.Error.WriteLine($"error: unrecognised argument '{args[i]}'");
                    return 2;
            }
        }

        if (string.IsNullOrWhiteSpace(package) || package.Contains('/') || package.Contains('\\'))
        {
            Console.Error.WriteLine($"error: package id '{package}' is invalid — it composes a URL");
            return 2;
        }

        if (string.IsNullOrWhiteSpace(key))
        {
            // No anonymous fallback, deliberately: these are compiled assemblies for packages that
            // may be paid, and "open when unconfigured" is how the registry once served private
            // sources to anyone who knew the URL.
            Console.Error.WriteLine(
                "error: no instance key — pass --key or --key-env. The registry authenticates the "
                + "caller as a REGISTERED INSTANCE; there is no anonymous bundle read.");
            return 2;
        }

        // 🚨 No HttpClient.Timeout: it is ONE clock over the headers and the whole body, so a large
        // healthy bundle and a registry that never answered failed with the same TaskCanceledException
        // (#10187). Receive bounds each stage instead, and names the one that failed.
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.Add("Authorization", $"Bearer {key}");
        http.DefaultRequestHeaders.Add("Accept", "application/octet-stream");

        if (version is null)
        {
            version = await ResolveVersionAsync(http, registry, package, silenceBudget, ct).ConfigureAwait(false);
            if (version is null)
            {
                Console.Error.WriteLine(
                    $"error: the registry serves no bundle for '{package}' — it has not published "
                    + "for this framework, or this instance's grant does not cover it (the two are "
                    + "deliberately indistinguishable from outside).");
                return 3;
            }
        }

        var url = $"{registry}{RoutePrefix}/{Uri.EscapeDataString(package)}/{Uri.EscapeDataString(version)}";
        var (status, bytes) = await ReceiveAsync(
            http, url, $"Bundle for {package}@{version}", registry, silenceBudget, ct).ConfigureAwait(false);
        if (!IsSuccess(status))
        {
            Console.Error.WriteLine($"error: registry answered {(int)status} for {url}");
            return 3;
        }

        // BundleReader validates every declared path before returning it — a rooted or
        // parent-traversing entry throws rather than being written next to this tool's output.
        var (manifest, files) = Parsed(
            $"Bundle for {package}@{version}", registry, bytes, BundleReader.ReadContent);
        if (files.Count == 0)
        {
            Console.Error.WriteLine(
                $"error: bundle {package}@{version} carries no node definitions — it is an "
                + "assemblies-only bundle, which can stamp existing nodes but cannot stand in for "
                + "the package. Its producer must pack with --content.");
            return 4;
        }

        var target = Path.Combine(outputDirectory, package);
        Materialise(files, target);

        Console.WriteLine(
            $"fetched {package}@{manifest?.Version ?? version} → {target} "
            + $"({files.Count} file(s), built against MVID {manifest?.FrameworkMvid ?? "(unrecorded)"})");
        return 0;
    }

    /// <summary>
    /// Writes the fetched tree to <paramref name="target"/>, REPLACING whatever was there.
    ///
    /// <para>🚨 Replace, never merge — and this is what makes a package's
    /// <c>content.includeSource</c> flip actually take effect. Merging would leave every file the
    /// new release no longer ships still sitting on disk: flip source OFF and yesterday's
    /// <c>Source/*.cs</c> would remain, so the consumer keeps compiling against code the producer
    /// deliberately withheld and nothing anywhere reports it. The same applies to any file a
    /// release drops — a merged tree is neither the old release nor the new one, and a build
    /// against that mix is reproducible from no commit at all.</para>
    ///
    /// <para>Public rather than internal-with-a-friendship: it is a real operation of this tool, and
    /// a seam a test can reach without the tool having to trust a test assembly by name.</para>
    /// </summary>
    /// <param name="files">The declared tree, already validated by <see cref="BundleReader"/>.</param>
    /// <param name="target">Directory the package is materialised into.</param>
    public static void Materialise(IReadOnlyList<BundleReader.ContentFile> files, string target)
    {
        if (Directory.Exists(target))
            Directory.Delete(target, recursive: true);

        foreach (var file in files)
        {
            var destination = Path.Combine(
                target, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.WriteAllBytes(destination, file.Bytes);
        }
    }

    /// <summary>
    /// Asks the registry which version it currently serves for this package.
    ///
    /// <para>🚨 The index is the ONLY resolution source. Guessing a version from a local
    /// manifest.lock would defeat the point: the whole question is what the registry HAS, and a
    /// local file describes what this checkout thinks — which is exactly the divergence a fetch is
    /// supposed to remove.</para>
    /// </summary>
    private static async Task<string?> ResolveVersionAsync(
        HttpClient http, string registry, string package, TimeSpan silenceBudget, CancellationToken ct)
    {
        var (status, body) = await ReceiveAsync(
            http, $"{registry}{RoutePrefix}/index.json", "Bundle index", registry, silenceBudget, ct)
            .ConfigureAwait(false);
        if (!IsSuccess(status))
            return null;

        var index = Parsed("Bundle index", registry, body, bytes => JsonSerializer.Deserialize<BundleIndex>(bytes, Json));
        return index?.Bundles?
            .FirstOrDefault(b => string.Equals(b.Plugin, package, StringComparison.OrdinalIgnoreCase))
            ?.Version;
    }

    /// <summary>Reads a payload that arrived whole. One that does not parse, or that declares a path
    /// outside its own tree, is the registry's to fix: refused by name, before anything is written.</summary>
    private static T Parsed<T>(string transfer, string registry, byte[] body, Func<byte[], T> parse)
    {
        try
        {
            return parse(body);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException)
        {
            throw new ModuleFetchException(
                ModuleFetchStage.CorruptPayload, body.Length,
                $"{transfer}: all {body.Length} byte(s) arrived from {registry}, but they are corrupt — {ex.Message}", ex);
        }
    }

    private static bool IsSuccess(HttpStatusCode status) => (int)status is >= 200 and < 300;

    /// <summary>
    /// Receives one registry answer, each stage under its own bound: the response has to BEGIN within
    /// <paramref name="silenceBudget"/>, every chunk of the body resets a deadline of the same length,
    /// and the body may not exceed <see cref="HttpClient.MaxResponseContentBufferSize"/> — the bound a
    /// buffering read carries and a streaming one does not. The same three stages as the portal's
    /// <c>PluginBundleClient</c>; restated here because referencing that project would put the portal's
    /// hosting code into the closure that keys this tool's cached build.
    /// </summary>
    /// <param name="http">The client; its own <see cref="HttpClient.Timeout"/> must be infinite.</param>
    /// <param name="url">What to fetch.</param>
    /// <param name="transfer">What it is, as a reader would name it.</param>
    /// <param name="registry">The registry it comes from.</param>
    /// <param name="silenceBudget">How long the registry may send nothing.</param>
    /// <param name="ct">The caller's cancellation, which is never reported as a stall.</param>
    /// <returns>The status and the body.</returns>
    /// <exception cref="ModuleFetchException">A stage exceeded its bound.</exception>
    public static async Task<(HttpStatusCode Status, byte[] Body)> ReceiveAsync(
        HttpClient http, string url, string transfer, string registry, TimeSpan silenceBudget, CancellationToken ct)
    {
        var startedAt = Stopwatch.GetTimestamp();
        var byteBound = http.MaxResponseContentBufferSize;
        long received = 0;
        long? declared = null;
        ModuleFetchException Refused(ModuleFetchStage stage)
        {
            var arrived = $"{received} of {declared?.ToString() ?? "an undeclared number of"} byte(s) had arrived "
                + $"after {Stopwatch.GetElapsedTime(startedAt).TotalSeconds:0} s";
            return new(stage, received, $"{transfer}: " + stage switch
            {
                ModuleFetchStage.NoResponse =>
                    $"the registry at {registry} did not begin a response within {silenceBudget.TotalSeconds:0} s — "
                    + "the stall is before the first byte, not in the transfer",
                ModuleFetchStage.StalledMidBody =>
                    $"the registry at {registry} sent no data for {silenceBudget.TotalSeconds:0} s; {arrived}",
                _ => $"the body from {registry} is larger than the {byteBound} byte(s) this tool accepts; {arrived}",
            });
        }

        using var silence = CancellationTokenSource.CreateLinkedTokenSource(ct);
        silence.CancelAfter(silenceBudget);
        var stage = ModuleFetchStage.NoResponse;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, silence.Token).ConfigureAwait(false);
            stage = ModuleFetchStage.StalledMidBody;
            silence.CancelAfter(silenceBudget);

            declared = response.Content.Headers.ContentLength;
            if (declared > byteBound)
                throw Refused(ModuleFetchStage.OverSize);

            await using var body = await response.Content.ReadAsStreamAsync(silence.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            while (await body.ReadAsync(chunk, silence.Token).ConfigureAwait(false) is var read and > 0)
            {
                received += read;
                if (received > byteBound)
                    throw Refused(ModuleFetchStage.OverSize);
                buffer.Write(chunk, 0, read);
                silence.CancelAfter(silenceBudget);
            }

            return (response.StatusCode, buffer.ToArray());
        }
        // The token, not the exception's type, says whose clock ran out.
        catch (Exception ex) when (
            ex is not ModuleFetchException && silence.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw Refused(stage);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            // Refused, unresolvable, no TLS, or reset mid-body: the transport's own sentence is the cause.
            throw new ModuleFetchException(
                ModuleFetchStage.ConnectionFailed, received,
                $"{transfer}: the connection to the registry at {registry} failed after {received} byte(s) — "
                + (ex.InnerException?.Message ?? ex.Message), ex);
        }
    }
}

/// <summary>Where a registry transfer was refused — kept apart because they want opposite fixes.</summary>
public enum ModuleFetchStage
{
    /// <summary>No status line and no headers arrived within the silence budget.</summary>
    NoResponse,

    /// <summary>The transport failed: refused, unresolvable, no TLS, or reset while the body arrived.</summary>
    ConnectionFailed,

    /// <summary>The body went quiet for the whole silence budget.</summary>
    StalledMidBody,

    /// <summary>The body is larger than this tool accepts, declared or measured.</summary>
    OverSize,

    /// <summary>The whole body arrived and does not read as what was asked for.</summary>
    CorruptPayload,
}

/// <summary>A registry transfer refused at a named stage; the message carries the numbers.</summary>
/// <param name="stage">Where the transfer was refused.</param>
/// <param name="received">Bytes of the body that had arrived.</param>
/// <param name="message">The sentence the build log shows.</param>
/// <param name="cause">The transport's own failure, when there was one.</param>
public sealed class ModuleFetchException(
    ModuleFetchStage stage, long received, string message, Exception? cause = null) : Exception(message, cause)
{
    /// <summary>Where the transfer was refused.</summary>
    public ModuleFetchStage Stage { get; } = stage;

    /// <summary>Bytes of the body that had arrived.</summary>
    public long Received { get; } = received;
}
