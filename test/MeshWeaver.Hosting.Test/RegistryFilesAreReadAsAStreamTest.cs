using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reactive.Linq;
using System.Reactive;
using System.Text;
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
/// 🚨 MeshWeaver#9673 — a consumer reads a package's <c>/api/plugins/files</c> answer as a STREAM.
/// It used to let <see cref="HttpClient"/> buffer the whole answer into one byte array and then read
/// it into one string before parsing: two contiguous large-object-heap copies of a whole package
/// (Hosting ≈ 30 MiB of source) on every install and every retry. The registry answer here is an
/// <see cref="HttpContent"/> that records whether anything BUFFERED it; the parse must still return
/// every file and the served commit, and a refusal must still name its cause.
///
/// <para>Negative control: with the old read (<c>SendAsync(request)</c> + <c>ReadAsStringAsync</c>)
/// restored, <see cref="ABigAnswer_IsParsedOffTheWire_NeverBufferedWhole"/> goes red on
/// <c>Buffered</c> — the content cannot tell the two reads apart any other way.</para>
/// </summary>
public class RegistryFilesAreReadAsAStreamTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Url = "https://registry.test";
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";
    private static readonly PackageManifest Hosting = new() { Id = "Hosting", Name = "Hosting", Version = "1.0.0" };
    private readonly Registry registry = new();

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .AddPluginCatalog()
            .ConfigureServices(services => services
                .AddSingleton(new PluginCatalogOptions { InstallPreInstalledPackages = false })
                .AddSingleton<IHttpClientFactory>(new FakeFactory(registry)));

    [Fact(Timeout = 120_000)]
    public async Task ABigAnswer_IsParsedOffTheWire_NeverBufferedWhole()
    {
        var files = Enumerable.Range(0, 200)
            .Select(i => new PackageFile($"Type{i}/Source/File{i}.cs", new string('x', 16 * 1024)))
            .Append(new PackageFile("assets/logo.png", "", [1, 2, 3, 250]))
            .ToList();
        registry.Answer = () => new ProbeContent(Encoding.UTF8.GetBytes(
            PluginRegistryPayloads.Files(new PackageFetch(files, Sha))));
        var source = new RegistryPackageSource(Mesh, Url, "mwi_key");

        var fetched = await source.FetchPackage(Hosting, "HEAD", null)
            .Should().Within(TestTimeouts.Convergence).Emit("the fetch answers", TestContext.Current.CancellationToken);

        Assert.Equal(files.Select(f => (f.RelativePath, f.Content.Length, f.Binary?.Length)),
            fetched.Files.Select(f => (f.RelativePath, f.Content.Length, f.Binary?.Length)));
        Assert.Equal(Sha, fetched.Commit);
        var content = Assert.Single(registry.Served);
        Assert.False(content.Buffered, "the files answer was buffered whole before it was parsed");
        Assert.True(content.Streamed, "the files answer was never read as a stream");
    }

    [Fact(Timeout = 120_000)]
    public async Task ARefusal_StillNamesItsCause()
    {
        registry.Status = HttpStatusCode.BadGateway;
        registry.Answer = () => new StringContent("{\"error\":\"source unreachable\"}", Encoding.UTF8, "application/json");
        var source = new RegistryPackageSource(Mesh, Url, "mwi_key");

        var outcome = await source.FetchPackage(Hosting, "HEAD", null).Materialize()
            .Should().Within(TestTimeouts.Convergence).Emit("the fetch answers or fails", TestContext.Current.CancellationToken);

        Assert.Equal(NotificationKind.OnError, outcome.Kind);
        var error = Assert.IsType<RegistryResponseException>(outcome.Exception);

        Assert.Equal(HttpStatusCode.BadGateway, error.StatusCode);
        Assert.Contains("source unreachable", error.Message);
    }

    [Fact]
    public async Task TheStreamParse_ReadsWhatTheStringParseReads()
    {
        var fetched = new PackageFetch([new PackageFile("index.json", "{}"), new PackageFile("a.bin", "", [9, 8])], Sha);
        var json = PluginRegistryPayloads.Files(fetched);

        var fromStream = await PluginRegistryPayloads.ParseFilesAsync(
            new MemoryStream(Encoding.UTF8.GetBytes(json)), TestContext.Current.CancellationToken);
        var fromString = PluginRegistryPayloads.ParseFiles(json);

        Assert.Equal(fromString.Commit, fromStream.Commit);
        Assert.Equal(fromString.Files.Select(f => (f.RelativePath, f.Content, Convert.ToBase64String(f.Binary ?? []))),
            fromStream.Files.Select(f => (f.RelativePath, f.Content, Convert.ToBase64String(f.Binary ?? []))));
    }

    /// <summary>A body that says how it was read: buffered whole (<see cref="SerializeToStreamAsync"/>,
    /// which <c>LoadIntoBufferAsync</c> and <c>ReadAsStringAsync</c> go through) or as a stream.</summary>
    private sealed class ProbeContent(byte[] body) : HttpContent
    {
        public bool Buffered { get; private set; }
        public bool Streamed { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            Buffered = true;
            return stream.WriteAsync(body, 0, body.Length);
        }

        protected override Task<Stream> CreateContentReadStreamAsync()
        {
            Streamed = true;
            return Task.FromResult<Stream>(new MemoryStream(body, writable: false));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = body.Length;
            return true;
        }
    }

    private sealed class Registry : HttpMessageHandler
    {
        private System.Collections.Immutable.ImmutableList<ProbeContent> served = [];
        public Func<HttpContent> Answer { get; set; } = () => new StringContent("{\"files\":[]}");
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public System.Collections.Immutable.ImmutableList<ProbeContent> Served => served;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = Answer();
            if (content is ProbeContent probe)
                System.Collections.Immutable.ImmutableInterlocked.Update(ref served, l => l.Add(probe));
            return Task.FromResult(new HttpResponseMessage(Status) { Content = content });
        }
    }

    private sealed class FakeFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
