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
/// 🚨 Scenario — <b>a bundle whose manifest names no producing platform build is measured before it is
/// adopted</b> (MeshWeaver#10011).
///
/// <para><b>The incident (2026-12-23).</b> The registry re-served a publication without the producing
/// platform build its bake had recorded. The consumer read "none stated" as "older, accepted" and
/// adopted all 25 NodeType assemblies of a package, unmeasured, on a platform that lacks a property
/// they read; the package feed then failed with <c>MissingMethodException</c> every minute.</para>
///
/// <para>Driven through the real registry client against a fake registry, on both of its routes: the
/// ordinary bundle and the sealed download a held type asks for.</para>
/// </summary>
public class ARegistryBundleWithNoProducerIsMeasuredTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Package = "UnstatedPkg";
    private const string Version = "4.2.41";
    private const string LinksType = Package + "/Links";
    private const string NeedsNewerType = Package + "/NeedsNewer";

    private readonly string registryHost = $"registry-{Guid.NewGuid():N}.unstated.test";
    private readonly FakeRegistry registry = new();
    private readonly string cacheDirectory =
        Path.Combine(Path.GetTempPath(), "mw-unstated-producer-" + Guid.NewGuid().ToString("N"));

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .AddPluginCatalog()
            .ConfigureServices(services => services
                .AddSingleton<IHttpClientFactory>(new SingleHandlerClientFactory(registry)));

    /// <summary>The assembly that calls a member this platform lacks is refused and its record names no
    /// build; its sibling in the same bundle, whose members all resolve, is adopted.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnstatedProducer_AdoptsOnlyWhatLinksHere(bool sealedDownload)
    {
        var ct = TestContext.Current.CancellationToken;
        await CreateType("Links", ct);
        await CreateType("NeedsNewer", ct);
        registry.Bundle = BundleOf(producer: null);
        var client = new PluginBundleClient(Mesh, "https://" + registryHost, "mwi_unstated")
        {
            BundleCacheDirectory = cacheDirectory,
        };

        var adopted = sealedDownload
            ? await client.AdoptSealed(Package, Version).FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct)
            : await client.Adopt(Package).FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

        adopted.Should().Be(1, "one of the two assemblies calls a member this platform does not carry");
        (await Definition(LinksType, d => d.LatestAssemblyPath is not null, ct)).LatestAssemblyPath
            .Should().NotBeNullOrEmpty("the control: a bundle that states no producer is still adoptable");
        (await Definition(NeedsNewerType, _ => true, ct)).LatestAssemblyPath
            .Should().BeNull("bytes that cannot run here are never recorded as the type's build");
    }

    private static byte[] BundleOf(string? producer)
    {
        var links = NewerPatchBundleAdoptionTest.Emit("Links", "public static class Probe { }",
            NewerPatchBundleAdoptionTest.References());
        var needsNewer = NewerPatchBundleAdoptionTest.NeedsNewerSurface("NeedsNewer");
        using var buffer = new MemoryStream();
        BundleWriter.Write(buffer, Package, Version, PrebuiltAssemblySeeder.LiveFrameworkMvid,
            [
                new BundleWriter.AssemblyEntry(LinksType, () => new MemoryStream(links)),
                new BundleWriter.AssemblyEntry(NeedsNewerType, () => new MemoryStream(needsNewer)),
            ],
            sourceSha: null, content: null, sourceIncluded: null, producerPlatformVersion: producer);
        return buffer.ToArray();
    }

    private Task CreateType(string id, CancellationToken ct) =>
        Mesh.ServiceProvider.GetRequiredService<AccessService>()
            .RunAsSystem(() => NodeFactory.CreateNode(new MeshNode(id, Package)
            {
                NodeType = "NodeType",
                Name = id,
                State = MeshNodeState.Active,
                Content = new NodeTypeDefinition { Description = "adoption target" },
            }))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

    private Task<NodeTypeDefinition> Definition(string path, Func<NodeTypeDefinition, bool> until, CancellationToken ct) =>
        Mesh.GetMeshNodeStream(path)
            .Select(node => node.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions))
            .Where(definition => definition is not null && until(definition))
            .Select(definition => definition!)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

    private sealed class SingleHandlerClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    /// <summary>The registry's index, and the same bundle on its ordinary and its sealed route.</summary>
    private sealed class FakeRegistry : HttpMessageHandler
    {
        public byte[] Bundle { get; set; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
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
            return Task.FromResult(path.Contains($"/{Package}/", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Bundle) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
