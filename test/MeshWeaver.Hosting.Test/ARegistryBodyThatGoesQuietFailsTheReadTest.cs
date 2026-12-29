using System;
using System.Linq;
using System.Net.Http;
using System.Reactive.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.PluginCatalog;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// #10452: a registry that sends the headers and then stops must fail the read, whichever body it is, and
/// a body that is slow but still moving must arrive. Against a real socket, with the infinite client timeout
/// that the hosts' retry policy sets.
/// </summary>
public class ARegistryBodyThatGoesQuietFailsTheReadTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private static TimeSpan Silence => TestTimeouts.Quick / 6;

    /// <summary>Well past the silence limit: a read that hangs is a red test.</summary>
    private static TimeSpan Outer => TestTimeouts.Quick;

    private const string Repository = "portal";
    private const string Tags = """{"tags":["4.0.1","4.0.2"]}""";
    private const string Manifest = """{"schemaVersion":2,"layers":[]}""";
    private const string Blob = "the bytes of a package";
    private const string Token = """{"token":"a-pull-bearer"}""";

    private readonly Registry registry = new();
    private WebApplication? server;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) =>
        base.ConfigureMesh(builder).ConfigureServices(s => s.AddSingleton<IHttpClientFactory>(new Clients()));

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        server = builder.Build();
        server.Run(registry.Answer);
        await server.StartAsync(Ct);
    }

    public override async ValueTask DisposeAsync()
    {
        registry.Release();
        if (server is not null)
            await server.DisposeAsync();
        await base.DisposeAsync();
    }

    private IObservable<string> Read(string what)
    {
        var client = new OciRegistryClient(Mesh, server?.Urls.Single() ?? "", Observable.Return("a-key"))
        {
            SilenceLimit = Silence,
        };
        var destination = new System.IO.MemoryStream();
        return what switch
        {
            "manifest" => client.GetManifest(Repository, "4.0.1").Select(m => Encoding.UTF8.GetString(m.Bytes)),
            "bounded manifest" => client.GetManifest(Repository, "4.0.1", 4096).Select(m => Encoding.UTF8.GetString(m.Bytes)),
            "blob" => client.GetBlob(Repository, OciDigest.Of(Encoding.UTF8.GetBytes(Blob)), () => destination)
                .Select(_ => Encoding.UTF8.GetString(destination.ToArray())),
            _ => client.ListTags(Repository).Select(tags => string.Join(',', tags)),
        };
    }

    [Theory]
    [InlineData("tags")]
    [InlineData("manifest")]
    [InlineData("bounded manifest")]
    [InlineData("blob")]
    [InlineData("token")]
    public async Task ABodyThatStops_FailsTheRead(string what)
    {
        registry.Stalls = what == "token" ? "/token" : what == "tags" ? "/tags/" : what == "blob" ? "/blobs/" : "/manifests/";

        var fault = await Assert.ThrowsAsync<BundleTransferException>(() => Read(what).Timeout(Outer).Await(Ct));

        Assert.Equal(BundleTransferStage.StalledMidBody, fault.Stage);
        Assert.Equal(Registry.Prefix, fault.Received);
        Assert.True(TransientRegistryFailure.IsTransient(fault), "it is retried like a timeout");
    }

    /// <summary>The next read works: nothing of the failed one is kept.</summary>
    [Fact]
    public async Task AfterAStall_TheNextReadSucceeds()
    {
        registry.Stalls = "/tags/";
        await Assert.ThrowsAsync<BundleTransferException>(() => Read("tags").Timeout(Outer).Await(Ct));
        registry.Stalls = "";
        Assert.Equal("4.0.1,4.0.2", await Read("tags").Timeout(Outer).Await(Ct));
    }

    /// <summary>The limit is on silence, not on the whole transfer.</summary>
    [Theory]
    [InlineData("tags", "4.0.1,4.0.2")]
    [InlineData("manifest", Manifest)]
    [InlineData("blob", Blob)]
    public async Task ASlowBodyThatKeepsMoving_Arrives(string what, string expected)
    {
        registry.Gap = Silence / 3;
        var started = System.Diagnostics.Stopwatch.StartNew();

        Assert.Equal(expected, await Read(what).Timeout(2 * Outer).Await(Ct));

        Assert.True(started.Elapsed > 1.5 * Silence, $"took {started.Elapsed}, too short to prove anything");
    }

    private sealed class Clients : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new() { Timeout = Timeout.InfiniteTimeSpan };
    }

    private sealed class Registry
    {
        internal const int Prefix = 8;
        private const int SlowChunks = 7;
        private readonly CancellationTokenSource released = new();

        public string Stalls = "";
        public TimeSpan Gap;

        public void Release() => released.Cancel();

        public async Task Answer(HttpContext context)
        {
            var path = context.Request.Path.Value ?? "";
            if (path != "/token" && context.Request.Headers.Authorization.Count == 0)
            {
                context.Response.StatusCode = 401;
                context.Response.Headers.WWWAuthenticate = $"Bearer realm=\"http://{context.Request.Host}/token\",service=\"registry\"";
                return;
            }
            var body = Encoding.UTF8.GetBytes(path switch
            {
                "/token" => Token,
                _ when path.Contains("/tags/") => Tags,
                _ when path.Contains("/blobs/") => Blob,
                _ => Manifest,
            });
            if (Stalls.Length > 0 && path.Contains(Stalls))
            {
                await context.Response.Body.WriteAsync(body.AsMemory(0, Prefix));
                await context.Response.Body.FlushAsync();
                await Task.Delay(Timeout.Infinite, released.Token).ContinueWith(_ => { }, TaskScheduler.Default);
                return;
            }
            if (Gap == TimeSpan.Zero || path == "/token")
            {
                await context.Response.Body.WriteAsync(body);
                return;
            }
            foreach (var chunk in body.Chunk(body.Length / (SlowChunks - 1)))
            {
                await context.Response.Body.WriteAsync(chunk);
                await context.Response.Body.FlushAsync();
                await Task.Delay(Gap, released.Token);
            }
        }
    }
}
