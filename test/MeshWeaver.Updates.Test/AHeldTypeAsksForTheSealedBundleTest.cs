using System;
using System.Collections.Immutable;
using System.Net;
using System.Net.Http;
using System.Reactive.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Updates.Test;

/// <summary>
/// 🚨 Scenario — <b>a NodeType held for a bundle asks the registry for the SEALED bake first</b>
/// (fb-692a83c7).
///
/// <para><b>The incident (the build instance, 2026-11-30).</b> The build instance shares the
/// registry's framework identity, so the registry's ordinary bundle route served it the registry's
/// OWN build of every <c>Hosting/*</c> NodeType: no source fingerprint, labelled with the module
/// version the registry had built it at (4.5.59 / 4.5.61). Ten types there held a
/// <c>StaleAdopted</c> build, and such a hold lifts only on a bundle whose fingerprint equals the
/// live source — so the held-NodeType lane re-adopted a bundle that could never lift it, 908
/// refusals in 24 h, while the bake sealed for that identity sat on the registry's share. The
/// registry's sealed download (<c>/api/plugins/bundles/sealed/{plugin}/{version}</c>) serves exactly
/// that bake.</para>
///
/// <para><b>The rule:</b> the lane asks the sealed download first; only a 404 there (nothing sealed
/// lists the package, or a registry that predates the route) takes the ordinary route. The witness
/// is the fake registry's own request log — which route was asked, in which lane.</para>
/// </summary>
public class AHeldTypeAsksForTheSealedBundleTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Token = "mwi_held_sealed";
    private const string Package = "SealedPkg";
    private const string Version = "4.5.64";
    private const string HeldType = Package + "/AiApp";

    private readonly string registryHost = $"registry-{Guid.NewGuid():N}.sealed.test";
    private readonly FakeRegistry registry = new();

    private string RegistryUrl => "https://" + registryHost;

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .AddPluginCatalog()
            .ConfigureServices(services => services
                .AddSingleton<IHttpClientFactory>(new SingleHandlerClientFactory(registry)));

    /// <summary>A registry that seals the package: the held lane takes the sealed bake and never the
    /// registry's own build.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AHeldType_IsServedFromTheSealedDownload_NotTheRegistrysOwnBuild()
    {
        var ct = TestContext.Current.CancellationToken;
        await Install(ct);
        Hold();

        await Pass(new HeldNodeTypeBundleRetry(), ct);

        registry.SealedRequests.Should().Equal([$"{Package}/{Version}"],
            "the held type's package is asked for on the sealed download, at the advertised version");
        registry.SealedQueries.Should().OnlyContain(
            q => q.Contains("identity=" + Uri.EscapeDataString(PrebuiltAssemblySeeder.LiveFrameworkMvid), StringComparison.Ordinal),
            "in this instance's own lane");
        registry.OrdinaryRequests.Should().Be(0,
            "the registry's own fingerprint-less build can never lift a StaleAdopted hold, so it is not fetched");
    }

    /// <summary>A registry that seals nothing for the package — or predates the sealed download —
    /// answers 404 there, and the lane takes the ordinary route exactly as before.</summary>
    [Fact(Timeout = 120_000)]
    public async Task NothingSealed_FallsBackToTheOrdinaryRoute()
    {
        var ct = TestContext.Current.CancellationToken;
        await Install(ct);
        Hold();
        registry.Seals = false;

        await Pass(new HeldNodeTypeBundleRetry(), ct);

        registry.SealedRequests.Should().Equal([$"{Package}/{Version}"]);
        registry.OrdinaryRequests.Should().Be(1, "a 404 on the sealed download is not a reason to adopt nothing");
    }

    private void Hold()
    {
        var now = DateTimeOffset.UtcNow;
        var record = (HeldType, (NodeTypeDefinition?)new NodeTypeDefinition
        {
            Configuration = "config => config",
            CompilationStatus = CompilationStatus.Ok,
            CompiledFrameworkVersion = PrebuiltAssemblySeeder.LiveFrameworkMvid,
            BuildProvenance = BuildProvenance.StaleAdopted,
            LatestAssemblyCollection = "local",
            LatestAssemblyPath = $"{HeldType.Replace('/', '_')}/v1453.dll",
            DeliveryHoldReason = "Serving the last build this mesh holds; the current source (module version "
                                 + Version + ") is waiting for a bundle.",
        });
        Mesh.ServiceProvider.GetRequiredService<NodeTypeBakeReportRegistry>().RecordLiveRecords(
            NodeTypeLiveRecordCensus.Of([record], PrebuiltAssemblySeeder.LiveFrameworkMvid, now.AddHours(-2), now));
    }

    private Task Install(CancellationToken ct)
    {
        var record = MeshNode.FromPath($"{PackageInstaller.InstalledPartition}/{Package}") with
        {
            NodeType = PackageInstaller.PackageNodeType,
            Name = Package,
            State = MeshNodeState.Active,
            Content = new PackageManifest { Id = Package, Name = Package, Version = Version, TargetPartition = Package },
        };
        return Mesh.ServiceProvider.GetRequiredService<AccessService>()
            .RunAsSystem(() => NodeFactory.CreateOrUpdateNode(record))
            .Timeout(TestTimeouts.Convergence)
            .Await(ct);
    }

    private Task<int> Pass(HeldNodeTypeBundleRetry lane, CancellationToken ct) =>
        lane.Run(Mesh, new PluginBundleClient(Mesh, RegistryUrl, Token) { BundleCacheDirectory = cacheDirectory },
                RegistryUrl, "fleet", [Package], null)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

    private readonly string cacheDirectory =
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mw-held-sealed-test-" + Guid.NewGuid().ToString("N"));

    private sealed class SingleHandlerClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    /// <summary>The registry's index, its ordinary bundle route and its sealed download.</summary>
    private sealed class FakeRegistry : HttpMessageHandler
    {
        private ImmutableList<string> sealedRequests = ImmutableList<string>.Empty;
        private ImmutableList<string> sealedQueries = ImmutableList<string>.Empty;
        private int ordinaryRequests;

        public bool Seals { get; set; } = true;
        public ImmutableList<string> SealedRequests => sealedRequests;
        public ImmutableList<string> SealedQueries => sealedQueries;
        public int OrdinaryRequests => Volatile.Read(ref ordinaryRequests);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            var sealedPrefix = $"{PluginBundleClient.RoutePrefix}/{PluginBundleClient.SealedSegment}/";
            if (path == $"{PluginBundleClient.RoutePrefix}/index.json")
            {
                var host = request.RequestUri?.GetLeftPart(UriPartial.Authority) ?? "";
                var body = JsonSerializer.Serialize(new
                {
                    frameworkMvid = PrebuiltAssemblySeeder.LiveFrameworkMvid,
                    bundles = new[]
                    {
                        new { plugin = Package, version = Version, url = $"{host}{PluginBundleClient.RoutePrefix}/{Package}/{Version}" },
                    },
                }, PluginRegistryPayloads.Json);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                });
            }
            if (path.StartsWith(sealedPrefix, StringComparison.Ordinal))
            {
                ImmutableInterlocked.Update(ref sealedRequests, r => r.Add(path[sealedPrefix.Length..]));
                ImmutableInterlocked.Update(ref sealedQueries, q => q.Add(request.RequestUri?.Query ?? ""));
                // Not a bundle: the seeder adopts nothing from it. The lane's contract is WHICH route
                // it asks; the per-assembly gates are the install's own and are pinned elsewhere.
                return Task.FromResult(Seals
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("not a zip (sealed)")) }
                    : new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            if (path.StartsWith($"{PluginBundleClient.RoutePrefix}/{Package}/", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref ordinaryRequests);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Encoding.UTF8.GetBytes("not a zip (own build)")),
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
