using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// The registry states a strong ETag for every bundle archive and answers 304 to a matching
/// <c>If-None-Match</c> (it measured p50 2.0 s / p95 7.6 s per fetch before). The bundle client
/// keeps the bytes it downloaded beside that tag, asks conditionally the next time, and treats a
/// 304 as "keep the local bytes". Real client and HTTP stack; only the registry is a fake handler.
/// </summary>
public class ABundleDownloadIsConditionalTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Url = "https://registry.test";
    private readonly Registry registry = new();
    private readonly string cacheDirectory = Path.Combine(Path.GetTempPath(), "bundle-client-" + Guid.NewGuid().ToString("N"));

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .AddPluginCatalog()
            .ConfigureServices(services => services
                .AddSingleton(new PluginCatalogOptions { InstallPreInstalledPackages = false })
                .AddSingleton<IHttpClientFactory>(new Factory(registry)));

    private PluginBundleClient Client() =>
        new(Mesh, Url, "mwi_key") { BundleCacheDirectory = cacheDirectory };

    private static byte[] BytesOf(PluginBundleClient.FetchResult result)
    {
        using var archive = result.Bytes;
        archive.Should().NotBeNull();
        using var bytes = new MemoryStream();
        archive?.FromStart().CopyTo(bytes);
        return bytes.ToArray();
    }

    private async Task<PluginBundleClient.FetchResult> Download(PluginBundleClient client) =>
        await client.DownloadOverHttp("Cursor", "1.0.0")
            .Should().Within(TestTimeouts.Convergence).Emit("the download answers", TestContext.Current.CancellationToken);

    [Fact(Timeout = 120_000)]
    public async Task TheFirstDownload_IsUnconditional_AndKeepsTheBytes()
    {
        var ct = TestContext.Current.CancellationToken;
        ct.ThrowIfCancellationRequested();
        var first = await Download(Client());

        first.Kind.Should().Be(BundleAdoptionKind.Adopted);
        BytesOf(first).Should().Equal(registry.Body);
        registry.IfNoneMatch.Should().ContainSingle().Which.Should().BeNull("nothing is held yet");
    }

    [Fact(Timeout = 120_000)]
    public async Task ASecondDownload_PresentsTheTag_AndAThreeOhFourKeepsTheLocalBytes()
    {
        var ct = TestContext.Current.CancellationToken;
        ct.ThrowIfCancellationRequested();
        var client = Client();
        await Download(client);

        var second = await Download(client);

        registry.IfNoneMatch.Last().Should().Be(registry.ETag, "the held tag is presented");
        registry.Served200.Should().Be(1, "the archive was sent once");
        second.Kind.Should().Be(BundleAdoptionKind.Adopted);
        BytesOf(second).Should().Equal(registry.Body, "a 304 keeps the local bytes");
    }

    [Fact(Timeout = 120_000)]
    public async Task AChangedTag_IsServedInFull_AndReplacesTheHeldBytes()
    {
        var ct = TestContext.Current.CancellationToken;
        ct.ThrowIfCancellationRequested();
        var client = Client();
        await Download(client);

        registry.Replace("\"v2\"", [9, 9, 9, 9]);
        var changed = await Download(client);
        BytesOf(changed).Should().Equal(registry.Body, "the registry's tag moved, so the new archive was sent");
        registry.Served200.Should().Be(2);

        var again = await Download(client);
        registry.IfNoneMatch.Last().Should().Be("\"v2\"", "the new tag replaced the old one");
        BytesOf(again).Should().Equal([9, 9, 9, 9]);
        registry.Served200.Should().Be(2, "and is now a 304");
    }

    [Fact(Timeout = 120_000)]
    public async Task ARegistryThatStatesNoTag_IsNeverAskedConditionally()
    {
        var ct = TestContext.Current.CancellationToken;
        ct.ThrowIfCancellationRequested();
        registry.ETag = null;
        var client = Client();
        await Download(client);
        await Download(client);

        registry.IfNoneMatch.Should().OnlyContain(h => h == null);
        registry.Served200.Should().Be(2);
    }

    [Fact(Timeout = 120_000)]
    public async Task ACancelledKeep_LosesOnlyTheSaving_AndLeavesNoTempFile()
    {
        var ct = TestContext.Current.CancellationToken;
        var cache = new BundleBodyCache(cacheDirectory, BundleBodyCache.DefaultMaxBytes);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await cache.Keep("https://registry.test/x", "\"t\"", new MemoryStream([1, 2, 3]), cancelled.Token);

        cache.HeldTag("https://registry.test/x").Should().BeNull();
        (Directory.Exists(cacheDirectory) ? Directory.GetFiles(cacheDirectory, "*.tmp") : [])
            .Should().BeEmpty();
        await cache.Keep("https://registry.test/x", "\"t\"", new MemoryStream([1, 2, 3]), ct);
        cache.HeldTag("https://registry.test/x").Should().Be("\"t\"");
    }

    [Fact(Timeout = 120_000)]
    public async Task AStaleTempFile_IsSweptByThePrune()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(cacheDirectory);
        var orphan = Path.Combine(cacheDirectory, "dead.tmp");
        await File.WriteAllTextAsync(orphan, "x", ct);
        File.SetLastWriteTimeUtc(orphan, DateTime.UtcNow.AddHours(-3));

        await new BundleBodyCache(cacheDirectory, BundleBodyCache.DefaultMaxBytes)
            .Keep("https://registry.test/y", "\"t\"", new MemoryStream([1]), ct);

        File.Exists(orphan).Should().BeFalse();
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        try { Directory.Delete(cacheDirectory, recursive: true); } catch (IOException) { }
    }

    private sealed class Registry : HttpMessageHandler
    {
        private readonly object gate = new();
        private int served200;
        public string? ETag { get; set; } = "\"v1\"";
        public byte[] Body { get; private set; } = [1, 2, 3];
        public System.Collections.Generic.List<string?> IfNoneMatch { get; } = [];
        public int Served200 => Volatile.Read(ref served200);

        public void Replace(string etag, byte[] body)
        {
            lock (gate) { ETag = etag; Body = body; }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (gate)
            {
                var held = request.Headers.TryGetValues("If-None-Match", out var values) ? values.Single() : null;
                IfNoneMatch.Add(held);
                if (held is not null && held == ETag)
                    return Task.FromResult(WithTag(new HttpResponseMessage(HttpStatusCode.NotModified)));
                Interlocked.Increment(ref served200);
                return Task.FromResult(WithTag(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Body),
                }));
            }
        }

        private HttpResponseMessage WithTag(HttpResponseMessage response)
        {
            if (ETag is not null)
                response.Headers.ETag = System.Net.Http.Headers.EntityTagHeaderValue.Parse(ETag);
            return response;
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
