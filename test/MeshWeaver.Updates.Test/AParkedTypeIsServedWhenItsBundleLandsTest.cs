using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reactive.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Plugin.Packaging;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Updates.Test;

/// <summary>
/// 🚨 Scenario — <b>a type with nothing to serve was parked because its bundle was late; the bundle
/// lands, and the park ends by itself</b> (MeshWeaver#10356).
///
/// <para><b>The defect:</b> a type that still had a build went into a delivery hold, and the reconcile's
/// held-type lane asked the registry for its bundle on every pass. A type with NO usable build — every
/// module type right after a platform change that moves the framework identity — was parked at Error
/// instead, without the field that lane reads. Nothing asked for its bundle again, so the error page
/// outlived the reason for it: until a source change, a release request or a restart.</para>
///
/// <para>Production parts throughout: the framework-stale kickoff flips the type, the untracked-module
/// gate parks it, the live-record census reads the record, and the reconcile lane adopts a real bundle.</para>
/// </summary>
public class AParkedTypeIsServedWhenItsBundleLandsTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Package = "LatePkg";
    private const string Version = "4.2.41";
    private const string TypePath = Package + "/Links";

    private readonly string registryHost = $"registry-{Guid.NewGuid():N}.late.test";
    private readonly FakeRegistry registry = new();
    private readonly string cacheDirectory =
        Path.Combine(Path.GetTempPath(), "mw-late-bundle-" + Guid.NewGuid().ToString("N"));

    private string RegistryUrl => "https://" + registryHost;

    private NodeTypeCompileParkRegistry Parks =>
        Mesh.ServiceProvider.GetRequiredService<NodeTypeCompileParkRegistry>();

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .AddPluginCatalog()
            .ConfigureServices(services => services
                .AddSingleton<IPartitionSourceTracking>(new TracksNothing())
                .AddSingleton<IHttpClientFactory>(new SingleHandlerClientFactory(registry)));

    [Fact(Timeout = 120_000)]
    public async Task ATypeParkedForALateBundle_IsServed_OnThePassThatFindsTheBundle()
    {
        var ct = TestContext.Current.CancellationToken;
        await Install(ct);
        await CreateTypeOfThePreviousPlatform(ct);

        var parked = await Definition(d => d.CompilationStatus is CompilationStatus.Error, ct);
        Parks.IsParked(TypePath).Should().BeTrue("the premise: the gate parked it, there is no build to serve");
        parked.CompilationError.Should().Contain("MeshWeaver#3583");

        // Not published yet: the pass finds nothing, and the park stands.
        var lane = new HeldNodeTypeBundleRetry();
        (await Pass(lane, parked, ct)).Should().Be(0);
        (await Definition(_ => true, ct)).CompilationStatus.Should().Be(CompilationStatus.Error);

        registry.Bundle = Bundle();
        (await Pass(lane, parked, ct)).Should().Be(1, "the parked type waits for exactly this bundle");

        var served = await Definition(d => d.CompilationStatus is CompilationStatus.Ok, ct);
        served.LatestAssemblyPath.Should().NotBeNullOrEmpty();
        served.CompilationError.Should().BeNull();
        served.DeliveryHoldReason.Should().BeNull();

        // The process's own park goes too: left behind, it answers the type's next Pending with the
        // old refusal and turns a served type back into an error page.
        await AsSystem(() => Mesh.GetMeshNodeStream(TypePath)
            .Update<NodeTypeDefinition>(d => d with { CompilationStatus = CompilationStatus.Pending }), ct);
        var judgedAgain = await Definition(
            d => d.CompilationStatus is not (CompilationStatus.Pending or CompilationStatus.Compiling), ct);
        judgedAgain.CompilationStatus.Should().Be(CompilationStatus.Ok, judgedAgain.CompilationError ?? "it has a build");
        Parks.IsParked(TypePath).Should().BeFalse();
    }

    private Task<int> Pass(HeldNodeTypeBundleRetry lane, NodeTypeDefinition record, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        // What the standing catalog watch records on every change of a NodeType record.
        Mesh.ServiceProvider.GetRequiredService<NodeTypeBakeReportRegistry>().RecordLiveRecords(
            NodeTypeLiveRecordCensus.Of(
                [(TypePath, (NodeTypeDefinition?)record)], PrebuiltAssemblySeeder.LiveFrameworkMvid, now.AddHours(-1), now));
        return lane.Run(Mesh,
                new PluginBundleClient(Mesh, RegistryUrl, "mwi_late") { BundleCacheDirectory = cacheDirectory },
                RegistryUrl, "fleet", [Package], null)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
    }

    private static byte[] Bundle()
    {
        var bytes = NewerPatchBundleAdoptionTest.Emit("Links", "public static class Probe { }",
            NewerPatchBundleAdoptionTest.References());
        using var buffer = new MemoryStream();
        BundleWriter.Write(buffer, Package, Version, PrebuiltAssemblySeeder.LiveFrameworkMvid,
            [new BundleWriter.AssemblyEntry(TypePath, () => new MemoryStream(bytes))],
            sourceSha: null, content: null, sourceIncluded: null, producerPlatformVersion: null);
        return buffer.ToArray();
    }

    private Task Install(CancellationToken ct) =>
        AsSystem(() => NodeFactory.CreateOrUpdateNode(
            MeshNode.FromPath($"{PackageInstaller.InstalledPartition}/{Package}") with
            {
                NodeType = PackageInstaller.PackageNodeType,
                Name = Package,
                State = MeshNodeState.Active,
                Content = new PackageManifest { Id = Package, Name = Package, Version = Version, TargetPartition = Package },
            }), ct);

    private Task CreateTypeOfThePreviousPlatform(CancellationToken ct) =>
        AsSystem(() => NodeFactory.CreateNode(MeshNode.FromPath(TypePath) with
        {
            NodeType = MeshNode.NodeTypePath,
            Name = "Links",
            State = MeshNodeState.Active,
            Content = new NodeTypeDefinition
            {
                Configuration = "config => config",
                CompilationStatus = CompilationStatus.Ok,
                CompiledFrameworkVersion = "a-framework-of-the-previous-platform",
                LatestAssemblyCollection = "local",
                LatestAssemblyPath = "LatePkg_Links/previous.dll",
                AdoptedSourceFingerprint = "previousbundle00",
                BuildProvenance = BuildProvenance.AdoptedVerified,
            },
        }), ct);

    private Task AsSystem<T>(Func<IObservable<T>> write, CancellationToken ct) =>
        Mesh.ServiceProvider.GetRequiredService<AccessService>().RunAsSystem(write)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

    private Task<NodeTypeDefinition> Definition(Func<NodeTypeDefinition, bool> until, CancellationToken ct) =>
        Mesh.GetMeshNodeStream(TypePath)
            .Select(node => node.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions))
            .OfType<NodeTypeDefinition>()
            .Where(until)
            .FirstAsync().Timeout(TestTimeouts.CrossSilo).Await(ct);

    private sealed class TracksNothing : IPartitionSourceTracking
    {
        public IObservable<bool> IsTracked(string partition) => Observable.Return(false);
    }

    private sealed class SingleHandlerClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    /// <summary>A registry whose index names the bundle once it is published.</summary>
    private sealed class FakeRegistry : HttpMessageHandler
    {
        public byte[]? Bundle { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            if (path == $"{PluginBundleClient.RoutePrefix}/index.json")
            {
                var host = request.RequestUri?.GetLeftPart(UriPartial.Authority) ?? "";
                var entry = new { plugin = Package, version = Version, url = $"{host}{PluginBundleClient.RoutePrefix}/{Package}/{Version}" };
                var body = JsonSerializer.Serialize(new
                {
                    frameworkMvid = PrebuiltAssemblySeeder.LiveFrameworkMvid,
                    bundles = Bundle is null ? [] : new[] { entry },
                }, PluginRegistryPayloads.Json);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                });
            }
            return Task.FromResult(Bundle is { } bytes && path.Contains($"/{Package}/", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
