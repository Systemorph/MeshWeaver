using System;
using System.Collections.Immutable;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reactive.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// A package that ships no NodeType and no compiled module has nothing to adopt, so a registry that
/// does not advertise it is not a miss.
///
/// <para>Measured 2026-12-27: three packages of pages, skills and an agent held an instance's
/// <c>bundle_adoption</c> at Degraded although nothing was compiled in their place. No bake ever
/// seals such a package, so the status could not recover.</para>
///
/// <para><b>Negative controls:</b> a package that installed C# source, one whose partition holds a
/// NodeType, one that declares a module, and one with no install record all stay misses.</para>
/// </summary>
public class APackageWithoutNodeTypesIsNotABundleMissTest(ITestOutputHelper output)
    : MonolithMeshTestBase(output)
{
    private const string Package = "PagesOnlyPackage";

    private IMeshService Service => Mesh.ServiceProvider.GetRequiredService<IMeshService>();

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .AddPluginCatalog()
            .ConfigureServices(services => services
                .AddSingleton(new PluginCatalogOptions { InstallPreInstalledPackages = false })
                .AddSingleton<IHttpClientFactory>(new EmptyIndexFactory()));

    [Fact(Timeout = 300_000)]
    public async Task PagesOnly_IsNothingToAdopt() =>
        (await AdoptAfterInstalling(module: null, TestContext.Current.CancellationToken, new PackageFile($"{Package}/Guide.md", "# Guide")))
            .Kind.Should().Be(BundleAdoptionKind.NothingToAdopt);

    [Fact(Timeout = 300_000)]
    public async Task ASourceFile_StaysAMiss() =>
        (await AdoptAfterInstalling(module: null, TestContext.Current.CancellationToken,
                new PackageFile($"{Package}/Guide.md", "# Guide"),
                new PackageFile($"{Package}/Widget/Source/Widget.cs", "public record Widget;")))
            .Kind.Should().Be(BundleAdoptionKind.NotAdvertised);

    [Fact(Timeout = 300_000)]
    public async Task ANodeTypeInThePartition_StaysAMiss()
    {
        var ct = TestContext.Current.CancellationToken;
        await Install(module: null, ct, new PackageFile($"{Package}/Guide.md", "# Guide"));
        await CreateNodeType(ct);

        (await Adopt(ct)).Kind.Should().Be(BundleAdoptionKind.NotAdvertised);
    }

    /// <summary>A node-repo package keeps its files' paths, so the partition is the folder's name and
    /// not the id its manifest declares. The two may differ, if only in case.</summary>
    [Theory(Timeout = 300_000)]
    [InlineData(true, BundleAdoptionKind.NotAdvertised)]
    [InlineData(false, BundleAdoptionKind.NothingToAdopt)]
    public async Task TheFolderDecidesThePartition_NotTheDeclaredId(bool holdsNodeType, BundleAdoptionKind expected)
    {
        var ct = TestContext.Current.CancellationToken;
        const string declaredId = "pages-only";
        await Install(
            new PackageManifest { Id = declaredId, Kind = PackageKind.NodeRepo, SourceFolder = Package },
            ct,
            new PackageFile($"{Package}/index.json",
                $$"""{"id":"{{Package}}","name":"Pages","nodeType":"Space"}"""),
            new PackageFile($"{Package}/Guide.md", "# Guide"));
        if (holdsNodeType)
            await CreateNodeType(ct);

        (await Adopt(ct, declaredId)).Kind.Should().Be(expected);
    }

    private async Task CreateNodeType(CancellationToken ct)
    {
        await Service.CreateNode(new MeshNode("Widget", Package)
            {
                NodeType = MeshNode.NodeTypePath,
                State = MeshNodeState.Active,
                Content = new NodeTypeDefinition(),
            })
            .Should().Within(TestTimeouts.Convergence).Emit("the NodeType is created", ct);
        await Service.Query<MeshNode>(MeshQueryRequest
                .FromQuery($"path:{Package} scope:subtree nodeType:{MeshNode.NodeTypePath}").AsSystem())
            .Where(change => change.Items.Any(node => node.Path == $"{Package}/Widget"))
            .Take(1)
            .Should().Within(TestTimeouts.Convergence).Emit("the listing shows the NodeType", ct);
    }

    [Fact(Timeout = 300_000)]
    public async Task ADeclaredModule_StaysAMiss() =>
        (await AdoptAfterInstalling("MeshWeaver.PagesOnly", TestContext.Current.CancellationToken,
                new PackageFile($"{Package}/Guide.md", "# Guide")))
            .Kind.Should().Be(BundleAdoptionKind.NotAdvertised);

    [Fact(Timeout = 300_000)]
    public async Task NoInstallRecord_StaysAMiss() =>
        (await Adopt(TestContext.Current.CancellationToken)).Kind.Should().Be(BundleAdoptionKind.NotAdvertised);

    private async Task<BundleAdoptionOutcome> AdoptAfterInstalling(
        string? module, CancellationToken ct, params PackageFile[] files)
    {
        await Install(module, ct, files);
        return await Adopt(ct);
    }

    private Task Install(string? module, CancellationToken ct, params PackageFile[] files) =>
        Install(
            new PackageManifest
            {
                Id = Package,
                Kind = PackageKind.Content,
                TargetPartition = Package,
                SourceFolder = Package,
                Module = module,
            },
            ct, files);

    private async Task Install(PackageManifest manifest, CancellationToken ct, params PackageFile[] files) =>
        await PackageInstaller.Install(
                Mesh,
                manifest with
                {
                    Name = manifest.Id,
                    Version = "1.0.0",
                    ReleasedVersion = "1.0.0",
                    InstalledFiles = files.ToImmutableSortedDictionary(f => f.RelativePath, _ => "hash"),
                },
                files,
                "HEAD")
            .Should().Within(TestTimeouts.CrossSilo).Emit("the package installs", ct);

    private async Task<BundleAdoptionOutcome> Adopt(CancellationToken ct, string package = Package)
    {
        var adopted = await new PluginBundleClient(Mesh, "https://registry.test", "mwi_test").Adopt(package)
            .Should().Within(TestTimeouts.Convergence).Emit("the adoption answers", ct);
        adopted.Should().Be(0);
        return Mesh.ServiceProvider.GetRequiredService<BundleAdoptionLedger>()
            .Outcomes.Should().ContainSingle().Subject;
    }

    /// <summary>A registry on this lane that advertises no package at all.</summary>
    private sealed class EmptyIndexFactory : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/index.json", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"frameworkMvid\":\"" + PrebuiltAssemblySeeder.LiveFrameworkMvid + "\",\"bundles\":[]}",
                        Encoding.UTF8, "application/json"),
                }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
