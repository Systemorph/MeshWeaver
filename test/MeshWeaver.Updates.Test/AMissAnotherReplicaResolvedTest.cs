using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
/// 🚨 Scenario — <b>one replica adopts a bundle, and the others stop reporting their old miss</b>
/// (MeshWeaver#9874).
///
/// <para><b>The defect:</b> the NodeType records are shared by every replica, the adoption ledger
/// belongs to one process. Each replica missed part of a bundle at boot; one adopted it later and the
/// records' hold lifted for all. The held-type lane retries only for held types, so the other replicas
/// never asked again and <c>bundle_adoption</c> named the miss for the life of the process.</para>
///
/// <para><b>The rule:</b> a package not adopted in full, whose records are all settled, is asked for
/// once more — at most once per state of those records, and with nothing read when nothing is due.</para>
/// </summary>
public class AMissAnotherReplicaResolvedTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Package = "SharedPkg";
    private const string Version = "4.2.41";
    private const string LinksType = Package + "/Links";
    private const string NeedsNewerType = Package + "/NeedsNewer";

    private readonly string registryHost = $"registry-{Guid.NewGuid():N}.replica.test";
    private readonly FakeRegistry registry = new();
    private readonly string cacheDirectory =
        Path.Combine(Path.GetTempPath(), "mw-replica-miss-" + Guid.NewGuid().ToString("N"));

    private string RegistryUrl => "https://" + registryHost;
    private BundleAdoptionLedger Ledger => Mesh.ServiceProvider.GetRequiredService<BundleAdoptionLedger>();

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .AddPluginCatalog()
            .ConfigureServices(services => services
                .AddSingleton<IHttpClientFactory>(new SingleHandlerClientFactory(registry)));

    /// <summary>The incident: the record is adopted, this process still holds its boot miss. The next
    /// pass clears it; the pass after that asks nothing.</summary>
    [Fact(Timeout = 120_000)]
    public async Task TheOldMissIsReplaced_OnTheNextPass()
    {
        var ct = TestContext.Current.CancellationToken;
        await Install(ct);
        await CreateType("Links", ct);
        registry.Bundle = BundleOf(LinksType);
        // The other replica: a real adoption, which stamps the shared record.
        (await Client().Adopt(Package).FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct)).Should().Be(1);
        var adopted = await Definition(LinksType, d => d.LatestAssemblyPath is not null, ct);
        // This replica: its last attempt was the partial one at boot.
        RecordMiss(0, 1);
        Census((LinksType, adopted));
        var lane = new HeldNodeTypeBundleRetry();

        await Pass(lane, ct);

        Ledger.Misses.Should().BeEmpty("the records name the bundle's build, so nothing is missing here any more");
        (await Definition(LinksType, _ => true, ct)).LatestAssemblyPath
            .Should().Be(adopted.LatestAssemblyPath, "the build already served is left alone");

        var before = registry.Requests;
        await Pass(lane, ct);
        registry.Requests.Should().Be(before, "nothing is due, so not even the index is read");
    }

    /// <summary>The bound: a miss that is REAL stays a miss, and is asked about once per state of the
    /// package's records — not once per pass.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ARealMissStays_AndIsAskedOncePerChangeOfTheRecords()
    {
        var ct = TestContext.Current.CancellationToken;
        await Install(ct);
        await CreateType("Links", ct);
        await CreateType("NeedsNewer", ct);
        registry.Bundle = BundleOf(LinksType, NeedsNewerType);
        RecordMiss(1, 2);
        var lane = new HeldNodeTypeBundleRetry();

        Census((LinksType, Build("v1")), (NeedsNewerType, Build("v1")));
        await Pass(lane, ct);
        Ledger.Outcomes.Should().HaveCount(2, "asked once for this state of the records");
        Ledger.Misses.Should().ContainSingle("one assembly cannot run here").Which.Adopted.Should().Be(1);

        var before = registry.Requests;
        for (var pass = 0; pass < 3; pass++)
            await Pass(lane, ct);
        Ledger.Outcomes.Should().HaveCount(2, "the same records are never asked about twice");
        registry.Requests.Should().Be(before);

        Census((LinksType, Build("v1")), (NeedsNewerType, Build("v2")));
        await Pass(lane, ct);
        await Pass(lane, ct);
        Ledger.Outcomes.Should().HaveCount(3, "one record names another build: one more attempt");
    }

    /// <summary>A transfer that failed answered nothing, so the next pass asks again.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AFailedTransfer_IsAskedAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        await Install(ct);
        await CreateType("Links", ct);
        registry.Bundle = BundleOf(LinksType);
        RecordMiss(0, 1);
        Census((LinksType, Build("v1")));
        var lane = new HeldNodeTypeBundleRetry();

        registry.Status = HttpStatusCode.ServiceUnavailable;
        await Pass(lane, ct);
        Ledger.Misses.Should().ContainSingle();

        registry.Status = HttpStatusCode.OK;
        await Pass(lane, ct);
        Ledger.Misses.Should().BeEmpty("the registry answered, and the bundle was adopted");
    }

    /// <summary>#10306 — this replica's boot DOWNLOAD failed, another replica adopted, and the hold
    /// lifted: the next pass asks again here too. The pass
    /// after the one that succeeds asks nothing.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(BundleAdoptionKind.FetchFailed, HttpStatusCode.ServiceUnavailable)]
    [InlineData(BundleAdoptionKind.NotServed, HttpStatusCode.NotFound)]
    public async Task ADownloadThatFailedAtBoot_IsAskedAgain_OnceTheRecordsAreSettled(
        BundleAdoptionKind atBoot, HttpStatusCode refusal)
    {
        var ct = TestContext.Current.CancellationToken;
        await Install(ct);
        await CreateType("Links", ct);
        registry.Bundle = BundleOf(LinksType);
        (await Client().Adopt(Package).FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct)).Should().Be(1);
        var adopted = await Definition(LinksType, d => d.LatestAssemblyPath is not null, ct);
        Ledger.Record(new BundleAdoptionOutcome(Package, atBoot, RegistryUrl));
        var lane = new HeldNodeTypeBundleRetry();

        // Control: while the record is still held this lane leaves the package alone.
        HeldNodeTypeBundleRetry.PlanCaughtUp(Ledger.Misses, RegistryUrl,
            CensusOf((LinksType, adopted with { DeliveryHoldReason = "waiting" })).SettledStampOf, _ => null)
            .Should().BeEmpty();

        Census((LinksType, adopted));
        registry.Status = refusal;
        await Pass(lane, ct);
        Ledger.Misses.Should().ContainSingle("the bytes still do not arrive").Which.Kind.Should().Be(atBoot);

        registry.Status = HttpStatusCode.OK;
        await Pass(lane, ct);
        Ledger.Misses.Should().BeEmpty("the bytes arrived and the records already name that build");

        var before = registry.Requests;
        await Pass(lane, ct);
        registry.Requests.Should().Be(before);
    }

    /// <summary>A package without any NodeType (guides, skills) has no record that could settle. Its
    /// failed boot download is asked again like any other, and stops being asked once it arrived.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(BundleAdoptionKind.FetchFailed, HttpStatusCode.ServiceUnavailable)]
    [InlineData(BundleAdoptionKind.NotServed, HttpStatusCode.NotFound)]
    public async Task APackageWithoutNodeTypes_IsAskedAgain_AfterAFailedDownload(
        BundleAdoptionKind atBoot, HttpStatusCode refusal)
    {
        var ct = TestContext.Current.CancellationToken;
        await Install(ct);
        registry.Bundle = ContentOnlyBundle();
        registry.Status = refusal;
        (await Client().Adopt(Package).FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct)).Should().Be(0);
        Ledger.Misses.Should().ContainSingle().Which.Kind.Should().Be(atBoot);
        Census(("OtherPkg/Type", Build("v1")));
        var lane = new HeldNodeTypeBundleRetry();

        await Pass(lane, ct);
        Ledger.Misses.Should().ContainSingle("the registry still does not send it").Which.Kind.Should().Be(atBoot);

        registry.Status = HttpStatusCode.OK;
        await Pass(lane, ct);
        Ledger.Misses.Should().BeEmpty("the bundle arrived, and it states that it holds nothing to adopt");

        var before = registry.Requests;
        await Pass(lane, ct);
        registry.Requests.Should().Be(before, "nothing is due any more");
    }

    /// <summary>The registry did not offer the package when this process booted, and does now (it was
    /// rolled, or it published): the next pass adopts it. Until then the miss stands and nothing is
    /// downloaded, however many passes run.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(BundleAdoptionKind.NotAdvertised)]
    [InlineData(BundleAdoptionKind.FrameworkDeclined)]
    public async Task APackageTheIndexDidNotOffer_IsAdopted_OnceItDoes(BundleAdoptionKind atBoot)
    {
        var ct = TestContext.Current.CancellationToken;
        await Install(ct);
        await CreateType("Links", ct);
        registry.Bundle = BundleOf(LinksType);
        registry.Listed = atBoot != BundleAdoptionKind.NotAdvertised;
        registry.Framework = atBoot == BundleAdoptionKind.FrameworkDeclined
            ? "another-framework" : PrebuiltAssemblySeeder.LiveFrameworkMvid;
        (await Client().Adopt(Package).FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct)).Should().Be(0);
        Ledger.Misses.Should().ContainSingle().Which.Kind.Should().Be(atBoot);
        Census((LinksType, Build("v1")));
        var lane = new HeldNodeTypeBundleRetry();

        await Pass(lane, ct);
        await Pass(lane, ct);
        Ledger.Misses.Should().ContainSingle("the index still does not offer it").Which.Kind.Should().Be(atBoot);
        registry.Downloads.Should().Be(0);

        registry.Listed = true;
        registry.Framework = PrebuiltAssemblySeeder.LiveFrameworkMvid;
        await Pass(lane, ct);
        Ledger.Misses.Should().BeEmpty("the index offers the package now, and its bundle was adopted");

        var before = registry.Requests;
        await Pass(lane, ct);
        registry.Requests.Should().Be(before, "nothing is due any more");
    }

    /// <summary>An earlier attempt whose bytes WERE judged does not answer for a later one whose
    /// transfer failed: the failed one is still asked again, in the same state of the records.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AFailedTransfer_AfterAJudgedAttempt_IsStillAskedAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        await Install(ct);
        await CreateType("Links", ct);
        await CreateType("NeedsNewer", ct);
        registry.Bundle = BundleOf(LinksType, NeedsNewerType);
        RecordMiss(0, 2);
        Census((LinksType, Build("v1")), (NeedsNewerType, Build("v1")));
        var lane = new HeldNodeTypeBundleRetry();
        await Pass(lane, ct);
        Ledger.Misses.Should().ContainSingle().Which.Adopted.Should().Be(1, "the control: this attempt was judged");

        Census((LinksType, Build("v2")), (NeedsNewerType, Build("v1")));
        registry.Status = HttpStatusCode.ServiceUnavailable;
        await Pass(lane, ct);
        Ledger.Misses.Should().ContainSingle().Which.Kind.Should().Be(BundleAdoptionKind.FetchFailed);

        registry.Status = HttpStatusCode.OK;
        await Pass(lane, ct);
        Ledger.Misses.Should().ContainSingle().Which.Adopted.Should().Be(1, "the records did not move, but nothing had been judged");
    }

    /// <summary>The stamp covers settled records only, and moves with the build — not with the status.</summary>
    [Fact]
    public void OnlySettledRecordsAreStamped_AndOnlyABuildMovesTheStamp()
    {
        string? Stamp(params (string, NodeTypeDefinition?)[] records) =>
            CensusOf(records).SettledStampOf(Package);

        var settled = Stamp((LinksType, Build("v1")), (NeedsNewerType, Build("v1")));
        settled.Should().NotBeNull();
        Stamp((NeedsNewerType, Build("v1")), (LinksType, Build("v1"))).Should().Be(settled, "order is not a change");
        Stamp((LinksType, Build("v1") with { CompilationStatus = CompilationStatus.Compiling }),
            (NeedsNewerType, Build("v1"))).Should().Be(settled, "a status is not a build");
        Stamp((LinksType, Build("v2")), (NeedsNewerType, Build("v1"))).Should().NotBeNull().And.NotBe(settled);

        Stamp((LinksType, Build("v1")), (NeedsNewerType, Build("v1") with { DeliveryHoldReason = "waiting" }))
            .Should().BeNull("a held type is the held lane's");
        Stamp((LinksType, Build("v1")), (NeedsNewerType, Build("v1") with { CompiledFrameworkVersion = "another" }))
            .Should().BeNull("another image's build resolves nothing here");
        Stamp((LinksType, Build("v1")), (NeedsNewerType, null)).Should().BeNull("an unread record decides nothing");
        Stamp(("OtherPkg/Type", null)).Should().BeEmpty("a package without NodeType records has none to wait for");
    }

    /// <summary>Which misses are asked about: partial ones and ones the index did not offer, of this
    /// registry, with settled records.</summary>
    [Fact]
    public void OnlyAMissOfThisRegistryThatCanChange_IsAskedAbout()
    {
        var partial = new BundleAdoptionOutcome(Package, BundleAdoptionKind.Adopted, RegistryUrl + "/", Adopted: 1, Offered: 2);
        var settled = new Dictionary<string, string> { [Package] = "A" };
        int Due(BundleAdoptionOutcome miss, IReadOnlyDictionary<string, string> records, HeldNodeTypeBundleRetry.CaughtUp? last = null) =>
            HeldNodeTypeBundleRetry.PlanCaughtUp([miss], RegistryUrl, records.GetValueOrDefault, _ => last).Length;

        Due(partial, settled).Should().Be(1);
        Due(partial, new Dictionary<string, string>()).Should().Be(0, "a record is still held");
        Due(partial, settled, new("A", Judged: true)).Should().Be(0);
        Due(partial, settled, new("A", Judged: false)).Should().Be(1);
        Due(partial, settled, new("B", Judged: true)).Should().Be(1);
        Due(partial with { Registry = "https://other.example.com" }, settled).Should().Be(0);
        Due(new BundleAdoptionOutcome(Package, BundleAdoptionKind.NotAdvertised, RegistryUrl), settled, new("A", Judged: true))
            .Should().Be(1, "the index is what changes here, not the records");
        Due(new BundleAdoptionOutcome(Package, BundleAdoptionKind.BundleDeclined, RegistryUrl), settled).Should().Be(0);
        Due(partial with { Adopted = 2, ModulesNotServed = ["module 'X': not served"] }, settled)
            .Should().Be(0, "a module that was not served is not resolved by a NodeType record");
    }

    private static NodeTypeDefinition Build(string build) => new()
    {
        Description = "adoption target",
        CompilationStatus = CompilationStatus.Ok,
        CompiledFrameworkVersion = PrebuiltAssemblySeeder.LiveFrameworkMvid,
        LatestAssemblyCollection = "local",
        LatestAssemblyPath = build + ".dll",
    };

    private static NodeTypeLiveRecordCensus CensusOf(params (string, NodeTypeDefinition?)[] records)
    {
        var now = DateTimeOffset.UtcNow;
        return NodeTypeLiveRecordCensus.Of(records, PrebuiltAssemblySeeder.LiveFrameworkMvid, now.AddHours(-1), now);
    }

    private void Census(params (string, NodeTypeDefinition?)[] records) =>
        Mesh.ServiceProvider.GetRequiredService<NodeTypeBakeReportRegistry>().RecordLiveRecords(CensusOf(records));

    private void RecordMiss(int adopted, int offered) => Ledger.Record(
        new BundleAdoptionOutcome(Package, BundleAdoptionKind.Adopted, RegistryUrl, Adopted: adopted, Offered: offered));

    private PluginBundleClient Client() => new(Mesh, RegistryUrl, "mwi_replica") { BundleCacheDirectory = cacheDirectory };

    private Task<int> Pass(HeldNodeTypeBundleRetry lane, CancellationToken ct) =>
        lane.Run(Mesh, Client(), RegistryUrl, "fleet", [Package], null)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

    private static byte[] BundleOf(params string[] types)
    {
        using var buffer = new MemoryStream();
        BundleWriter.Write(buffer, Package, Version, PrebuiltAssemblySeeder.LiveFrameworkMvid,
            types.Select(type =>
            {
                var bytes = type == NeedsNewerType
                    ? NewerPatchBundleAdoptionTest.NeedsNewerSurface("NeedsNewer")
                    : NewerPatchBundleAdoptionTest.Emit("Links", "public static class Probe { }",
                        NewerPatchBundleAdoptionTest.References());
                return new BundleWriter.AssemblyEntry(type, () => new MemoryStream(bytes));
            }).ToArray(),
            sourceSha: null, content: null, sourceIncluded: null, producerPlatformVersion: null);
        return buffer.ToArray();
    }

    private static byte[] ContentOnlyBundle()
    {
        using var buffer = new MemoryStream();
        BundleWriter.Write(buffer, Package, Version, PrebuiltAssemblySeeder.LiveFrameworkMvid, [],
            sourceSha: null,
            content: [new BundleWriter.ContentEntry("Guide.md", () => new MemoryStream("# Guide"u8.ToArray()))],
            sourceIncluded: true, producerPlatformVersion: null);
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

    private Task CreateType(string id, CancellationToken ct) =>
        AsSystem(() => NodeFactory.CreateNode(new MeshNode(id, Package)
        {
            NodeType = "NodeType",
            Name = id,
            State = MeshNodeState.Active,
            Content = new NodeTypeDefinition { Description = "adoption target" },
        }), ct);

    private Task AsSystem<T>(Func<IObservable<T>> write, CancellationToken ct) =>
        Mesh.ServiceProvider.GetRequiredService<AccessService>().RunAsSystem(write)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

    private Task<NodeTypeDefinition> Definition(string path, Func<NodeTypeDefinition, bool> until, CancellationToken ct) =>
        Mesh.GetMeshNodeStream(path)
            .Select(node => node.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions))
            .OfType<NodeTypeDefinition>()
            .Where(until)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

    private sealed class SingleHandlerClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    /// <summary>The registry's index and one bundle, on its ordinary and its sealed route.</summary>
    private sealed class FakeRegistry : HttpMessageHandler
    {
        private int requests;
        public byte[] Bundle { get; set; } = [];
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public int Requests => Volatile.Read(ref requests);
        private int downloads;
        public int Downloads => Volatile.Read(ref downloads);
        public bool Listed { get; set; } = true;
        public string Framework { get; set; } = PrebuiltAssemblySeeder.LiveFrameworkMvid;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref requests);
            var path = request.RequestUri?.AbsolutePath ?? "";
            if (path == $"{PluginBundleClient.RoutePrefix}/index.json")
            {
                var host = request.RequestUri?.GetLeftPart(UriPartial.Authority) ?? "";
                var body = JsonSerializer.Serialize(new
                {
                    frameworkMvid = Framework,
                    bundles = new[]
                    {
                        new { plugin = Listed ? Package : "OtherPkg", version = Version, url = $"{host}{PluginBundleClient.RoutePrefix}/{Package}/{Version}" },
                    },
                }, PluginRegistryPayloads.Json);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                });
            }
            if (!path.Contains($"/{Package}/", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            Interlocked.Increment(ref downloads);
            return Task.FromResult(Status == HttpStatusCode.OK
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Bundle) }
                : new HttpResponseMessage(Status));
        }
    }
}
