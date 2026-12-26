using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Plugin.Packaging;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// An instance installing a module held the downloaded archive AND its whole decompressed closure in
/// memory until the module had landed, and read the closure back a second time when the install record's
/// owner landed it — several modules at once. Pinned here, over the real client: neither copy exists any
/// more, on both ways a module lands; a damaged archive still lands nothing; and no spool file survives.
/// </summary>
public class AModuleBundleIsFetchedToDiskTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Url = "https://registry.test";
    private const string Module = "Acme.Fetched";
    private const string Asset = "wwwroot/site.css";
    private const string Native = "runtimes/linux-x64/native/libengine.so";
    private const int FileBytes = 8 * 1024 * 1024;
    private const int Files = 8;
    private readonly string root = Path.Combine(Path.GetTempPath(), "mw-fetch-" + Guid.NewGuid().ToString("N"));
    private readonly Registry registry = new();

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .AddPluginCatalog()
            .ConfigureServices(services => services
                .AddSingleton(new PluginCatalogOptions { InstallPreInstalledPackages = false })
                .AddSingleton<IHttpClientFactory>(new Factory(registry))
                .AddSingleton(_ => new ModuleLandingService(null, root)));

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        try { Directory.Delete(root, recursive: true); }
        catch (IOException) { /* a temp directory that outlives the test is harmless */ }
        catch (UnauthorizedAccessException) { /* likewise */ }
    }

    private string Spool => Path.Combine(root, "spool");

    private static IEnumerable<string> Landed(string root) =>
        !Directory.Exists(Path.Combine(root, "modules"))
            ? []
            : Directory.EnumerateFiles(Path.Combine(root, "modules"), "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(Path.Combine(root, "modules"), f).Replace('\\', '/'))
                .Where(f => f.StartsWith(Module + "@", StringComparison.Ordinal));

    /// <summary>One adoption of the served bundle, exactly as the module lanes run it once it is planned.</summary>
    private async Task<ModuleAdoptOutcome> Adopt(string packagePath)
    {
        var client = new PluginBundleClient(Mesh, Url, "mwi_key")
        {
            BundleCacheDirectory = Path.Combine(root, "cache"),
            BundleSpoolDirectory = Spool,
        };
        var bundle = new PluginBundleClient.BundleRef("Fetched", "1.0.0", "", Module)
        {
            FrameworkMvid = PrebuiltAssemblySeeder.LiveFrameworkMvid,
        };
        var plan = new PluginBundleClient.ModuleAdoptionPlan(
            new ModuleAdoptOutcome { Registry = Url }, bundle, new PluginBundleClient.BundleIndex(null, []));
        return await client.ExecuteModuleAdoption(plan, "Fetched", Module, packagePath)
            .Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
    }

    private static byte[] Bundle(int files, int fileBytes, bool damaged = false)
    {
        var random = new Random(7);
        var names = Enumerable.Range(0, files).Select(i => $"{Module}.L{i}.dll").ToArray();
        var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string path, byte[] bytes)
            {
                using var stream = zip.CreateEntry(path, CompressionLevel.NoCompression).Open();
                stream.Write(bytes);
            }
            Add(NuGetPackageWriter.ManifestEntry, JsonSerializer.SerializeToUtf8Bytes(new
            {
                plugin = "Fetched",
                version = "1.0.0",
                frameworkMvid = PrebuiltAssemblySeeder.LiveFrameworkMvid,
                module = new
                {
                    assemblyName = Module,
                    assemblies = names.Prepend(Module + ".dll"),
                    staticAssets = new[] { Asset },
                    nativeAssets = new[] { Native },
                },
            }));
            Add(NuGetPackageWriter.ModuleEntryPathFor(Module + ".dll"),
                File.ReadAllBytes(typeof(BundleReader).Assembly.Location));
            Add(NuGetPackageWriter.ModuleAssetEntryPathFor(Asset), [1, 2, 3]);
            Add(NuGetPackageWriter.ModuleNativeEntryPathFor(Native), [4, 5, 6]);
            foreach (var name in names)
            {
                var bytes = new byte[fileBytes];
                random.NextBytes(bytes);
                Add(NuGetPackageWriter.ModuleEntryPathFor(name), bytes);
            }
        }
        var archive = buffer.ToArray();
        if (damaged)
            // Inside the last stored payload: the archive opens, its entry's checksum does not hold.
            archive[^(fileBytes / 2 + 1024)] ^= 0xFF;
        return archive;
    }

    /// <summary>
    /// What an adoption allocates must not grow with the closure it lands. The old path allocated the
    /// archive at least twice and the closure once — once more when the owner read the staged files back.
    ///
    /// <para>🚨 Only the DIFFERENCE between two adoptions says that (#10131). An adoption also allocates
    /// what has nothing to do with its payload: the platform check reads a platform assembly and every
    /// type name in it (about 28 MB), and a landing through an install record builds the record's hub
    /// when none is alive (about 6 MB, and whether one is alive when the measurement starts is a race).
    /// So the same adoption runs first with files of a few bytes: once for the one-time costs, once to
    /// measure the fixed ones. The bound is a quarter of the closure, which one copy of either the
    /// archive or the closure exceeds four times and the record's hub stays well under.</para>
    /// </summary>
    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAdoption_AllocatesLessThanTheClosureItLands(bool withInstallRecord)
    {
        var ct = TestContext.Current.CancellationToken;
        var path = $"{PackageInstaller.InstalledPartition}/Fetched";
        if (withInstallRecord)
            await Mesh.ServiceProvider.GetRequiredService<AccessService>().RunAsSystem(() =>
                    Mesh.ServiceProvider.GetRequiredService<IMeshService>().CreateNode(MeshNode.FromPath(path) with
                    {
                        NodeType = PackageInstaller.PackageNodeType,
                        Name = "Fetched",
                        State = MeshNodeState.Active,
                        Content = new PackageManifest
                        {
                            Id = "Fetched", Name = "Fetched", Source = "Plugins", Version = "1.0.0",
                            TargetPartition = "Fetched", Module = Module,
                        },
                    }))
                .Should().Within(TestTimeouts.Convergence).Emit("the install record is created", ct);
        Directory.CreateDirectory(root);
        await AllocatedByAdopting(path, "small", 16, ct);
        var fixedCost = await AllocatedByAdopting(path, "small-again", 32, ct);
        var allocated = await AllocatedByAdopting(path, "large", FileBytes, ct);

        (allocated - fixedCost).Should().BeLessThan(Files * (long)FileBytes / 4,
            "neither the archive nor the closure is held in memory");
        var staged = Path.Combine(root, "modules", ModuleLandingService.LandingRequestsFolder);
        Directory.Exists(staged).Should().Be(withInstallRecord, "a package with an install record lands through its owner");
        if (withInstallRecord)
            Directory.EnumerateFileSystemEntries(staged).Should().BeEmpty("the staged copy is dropped on the answer");
    }

    /// <summary>What the process allocates while it adopts a bundle whose <see cref="Files"/> payload files
    /// have <paramref name="fileBytes"/> bytes each. The suite runs one test at a time.</summary>
    private async Task<long> AllocatedByAdopting(string packagePath, string name, int fileBytes, CancellationToken ct)
    {
        registry.File = Path.Combine(root, name + ".zip");
        await File.WriteAllBytesAsync(registry.File, Bundle(Files, fileBytes), ct);
        var earlier = Landed(root).ToHashSet(StringComparer.Ordinal);

        var before = GC.GetTotalAllocatedBytes(precise: true);
        var outcome = await Adopt(packagePath);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        outcome.Failure.Should().BeNull();
        outcome.FilesLanded.Should().Be(Files + 1);
        var landed = Landed(root).Where(f => !earlier.Contains(f)).ToArray();
        landed.Should().Contain(f => f.EndsWith("/" + Asset, StringComparison.Ordinal))
            .And.Contain(f => f.EndsWith("/" + Native, StringComparison.Ordinal))
            .And.HaveCount(Files + 3);
        landed.Where(f => f.Contains(".L", StringComparison.Ordinal))
            .Select(f => new FileInfo(Path.Combine(root, "modules", f)).Length)
            .Should().OnlyContain(length => length == fileBytes, "this bundle landed, not an earlier one");
        Directory.EnumerateFiles(Spool).Should().BeEmpty("the download is deleted once its landing answered");
        return allocated;
    }

    [Fact(Timeout = 120_000)]
    public async Task ADamagedArchive_LandsNothing_AndLeavesNoSpool()
    {
        Directory.CreateDirectory(root);
        registry.File = Path.Combine(root, "served.zip");
        await File.WriteAllBytesAsync(registry.File, Bundle(1, 64 * 1024, damaged: true), TestContext.Current.CancellationToken);

        var refusal = await Record.ExceptionAsync(() => Adopt($"{PackageInstaller.InstalledPartition}/Fetched"));

        refusal.Should().BeOfType<InvalidDataException>("the entry's checksum does not hold");
        Landed(root).Should().BeEmpty();
        Directory.EnumerateFiles(Spool).Should().BeEmpty();
    }

    /// <summary>The files are read again when they are written. A source answering differently then — a
    /// staged file altered on the shared volume — must not land under the address of the first reading.</summary>
    [Fact(Timeout = 120_000)]
    public async Task BytesThatChangeAfterTheyWereMeasured_LandNothing()
    {
        var reads = 0;
        var landing = Mesh.ServiceProvider.GetRequiredService<ModuleLandingService>();
        var arguments = new ModuleLandingArguments(Module,
        [
            ModuleBundleEntry.Of(Module + ".dll", await File.ReadAllBytesAsync(
                typeof(BundleReader).Assembly.Location, TestContext.Current.CancellationToken)),
            ModuleBundleEntry.From(Module + ".L0.dll", 3,
                () => new MemoryStream(Interlocked.Increment(ref reads) == 1 ? [1, 2, 3] : [1, 2, 4])),
        ]);

        var refusal = await Record.ExceptionAsync(() => landing.LandUnlessUninstalled(arguments)
            .Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken));

        refusal.Should().BeOfType<InvalidDataException>();
        reads.Should().Be(2, "hashed once, then read again to be written");
        Landed(root).Should().BeEmpty();
        ModuleActivationSidecar.Read(root).Entries.Should().BeEmpty("nothing landed, so nothing is recorded");
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    /// <summary>Serves one file, streamed: the registry's own copy must not count as the client's.</summary>
    private sealed class Registry : HttpMessageHandler
    {
        public string File { get; set; } = "";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(System.IO.File.OpenRead(File)),
            };
            response.Headers.ETag = new EntityTagHeaderValue($"\"{Path.GetFileNameWithoutExtension(File)}\"");
            return Task.FromResult(response);
        }
    }
}
