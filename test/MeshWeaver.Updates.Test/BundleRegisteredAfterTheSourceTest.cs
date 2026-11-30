using System;
using System.Collections.Immutable;
using System.Linq;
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
/// 🚨 Scenario — <b>the bundle is registered AFTER the source, under the SAME version</b>.
///
/// <para><b>The incident (an enterprise client's test instance, 2026-11-30).</b> The source of
/// Underwriting 4.8.0 landed at 03:15Z; the bundle the registry then served for 4.8.0 had been baked
/// from the previous commit, its source fingerprint disagreed, it was declined, and thirteen
/// NodeTypes went into a delivery hold serving their last build. The matching bake of 4.8.0 was
/// registered at 03:30Z. The registry pushes no OCI artifact, so its index names the bundle by
/// version and URL only — and both were unchanged. The held-NodeType lane
/// (<see cref="HeldNodeTypeBundleRetry"/>) read the reference as already tried and suppressed it for
/// <see cref="HeldNodeTypeBundleRetry.ReattemptAfter"/> (six hours), so an hour later the record still
/// named the 03:15 decline.</para>
///
/// <para><b>The rule since the fix:</b> the HTTP route's archive is content-addressed with a strong
/// <c>ETag</c>; the attempt records it, and a pass whose reference is unchanged asks the route
/// conditionally which bytes it serves now. Unchanged bytes are one 304 and nothing is re-judged;
/// a rebake under the same version is downloaded once and adopted on that pass. The witness is the
/// fake registry's own request log and the adoption ledger — what was asked and what was judged —
/// because those are the facts the consumer cannot fake.</para>
/// </summary>
public class BundleRegisteredAfterTheSourceTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Token = "mwi_rebake_same_version";
    private const string Package = "RebakePkg";
    private const string Version = "4.8.0";
    private const string HeldType = Package + "/Submission";

    private readonly string registryHost = $"registry-{Guid.NewGuid():N}.rebake.test";
    private readonly FakeRegistry registry = new();

    private string RegistryUrl => "https://" + registryHost;

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .AddPluginCatalog()
            .ConfigureServices(services => services
                .AddSingleton<IHttpClientFactory>(new SingleHandlerClientFactory(registry)));

    private PluginBundleClient.BundleRef Bundle(string? artifact = null) =>
        new(Package, Version, $"{RegistryUrl}{PluginBundleClient.RoutePrefix}/{Package}/{Version}") { Artifact = artifact };

    // ── the decision ──────────────────────────────────────────────────────────────────────────

    /// <summary>An unchanged reference whose bytes changed is a retry; unchanged bytes, or an
    /// unknown tag on either side, are not — the reference and the bound decide those as before.</summary>
    [Fact]
    public void AnUnchangedReference_IsRetried_ExactlyWhenTheBytesBehindItChanged()
    {
        var now = new DateTimeOffset(2026, 11, 30, 3, 45, 0, TimeSpan.Zero);
        var advertised = new[] { Bundle() };
        var key = HeldNodeTypeBundleRetry.BundleKeyOf(advertised[0]);
        var tried = new HeldNodeTypeBundleRetry.Attempt(key, now.AddMinutes(-30)) { BytesTag = "\"gen-0315\"" };

        HeldNodeTypeBundleRetry.NeedsBytesProbe(advertised[0], tried, now, HeldNodeTypeBundleRetry.ReattemptAfter)
            .Should().BeTrue("the reference alone cannot tell a same-version rebake from the bytes already tried");

        var rebaked = HeldNodeTypeBundleRetry.Plan([HeldType], advertised, _ => tried, now,
            HeldNodeTypeBundleRetry.ReattemptAfter, _ => "\"gen-0330\"");
        rebaked.Should().ContainSingle("the 03:30 bake moved the bytes behind 4.8.0, and that is the bundle the hold waits for");
        rebaked[0].Because.Should().Contain("new bytes under the unchanged reference");

        HeldNodeTypeBundleRetry.Plan([HeldType], advertised, _ => tried, now,
                HeldNodeTypeBundleRetry.ReattemptAfter, _ => "\"gen-0315\"")
            .Should().BeEmpty("the same bytes were judged half an hour ago");
        HeldNodeTypeBundleRetry.Plan([HeldType], advertised, _ => tried, now,
                HeldNodeTypeBundleRetry.ReattemptAfter, _ => null)
            .Should().BeEmpty("an unknown current tag decides nothing");

        // An OCI artifact is its own identity: a rebake moves the key, so no probe is owed.
        HeldNodeTypeBundleRetry.NeedsBytesProbe(Bundle("cr.test/plugins/x@sha256:" + new string('a', 64)),
                tried with { BundleKey = "cr.test/plugins/x@sha256:" + new string('a', 64) }, now,
                HeldNodeTypeBundleRetry.ReattemptAfter)
            .Should().BeFalse();
    }

    // ── the lane, against a registry ──────────────────────────────────────────────────────────

    /// <summary>
    /// The incident end to end: pass 1 judges the 03:15 bytes; pass 2, with nothing rebaked, costs one
    /// conditional request that is answered 304 and judges nothing; the 03:30 rebake under the same
    /// version and URL is downloaded and judged on the very next pass.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ABundleRegisteredAfterTheSource_UnderTheSameVersion_IsAdoptedOnTheNextPass()
    {
        var ct = TestContext.Current.CancellationToken;
        var lane = new HeldNodeTypeBundleRetry();
        await Install(ct);
        Hold();

        // 03:15 — the source landed, the registry serves the previous commit's bake under 4.8.0.
        registry.Generation = "gen-0315";
        await Pass(lane, ct);
        registry.FullDownloads.Should().Equal(["gen-0315"]);
        registry.Requests.Should().Be(1, "the first pass after the hold adopts the advertised bundle once");

        // A pass with nothing rebaked: asked, conditionally — and answered without a body.
        var requestsBefore = registry.Requests;
        await Pass(lane, ct);
        registry.FullDownloads.Should().Equal(["gen-0315"], "unchanged bytes are never sent twice");
        registry.NotModified.Should().Be(1, "the pass asked which bytes 4.8.0 serves now, with the tag it holds");
        (registry.Requests - requestsBefore).Should().Be(1,
            "one conditional request and no adoption — the bytes judged at 03:15 are not judged again");

        // 03:30 — the matching bake is registered under the SAME version and URL.
        registry.Generation = "gen-0330";
        requestsBefore = registry.Requests;
        await Pass(lane, ct);
        registry.FullDownloads.Should().Equal(["gen-0315", "gen-0330"],
            "the rebake is downloaded once, on the pass that sees it");
        (registry.Requests - requestsBefore).Should().Be(2,
            "the conditional ask that found the new bytes, then the adoption — before the fix this waited six hours");
        registry.NotModified.Should().Be(2,
            "the adoption is answered from the bytes the ask just kept, so the rebake crosses the wire once");
        registry.IndexBundles.Should().OnlyContain(b => b == $"{Package}@{Version}",
            "the index never moved: the version and URL were the same throughout");
    }

    /// <summary>Control: a registry that states no ETag keeps the previous behaviour — the reference
    /// and the bound decide, and an unchanged index costs no request at all.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ARegistryThatStatesNoTag_IsDecidedByTheReferenceAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        var lane = new HeldNodeTypeBundleRetry();
        await Install(ct);
        Hold();
        registry.StatesTags = false;

        await Pass(lane, ct);
        await Pass(lane, ct);
        registry.FullDownloads.Should().HaveCount(1, "with no tag recorded there is nothing to ask conditionally");
        registry.NotModified.Should().Be(0);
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
            LatestAssemblyPath = $"{HeldType.Replace('/', '_')}/v474.dll",
            DeliveryHoldReason = "Serving the last build this mesh holds; the current source (module version "
                                 + Version + ") is waiting for a bundle.",
        });
        Mesh.ServiceProvider.GetRequiredService<NodeTypeBakeReportRegistry>().RecordLiveRecords(
            NodeTypeLiveRecordCensus.Of([record], PrebuiltAssemblySeeder.LiveFrameworkMvid, now.AddHours(-2), now));
    }

    /// <summary>The install record the lane requires before it adopts a package (Plugins/{id}).</summary>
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

    // One body cache per test, shared by every pass's client — as the process's one cache directory is.
    private readonly string cacheDirectory =
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mw-rebake-test-" + Guid.NewGuid().ToString("N"));

    /// <summary>Every client the plugin catalog asks for is a client over the fake registry.</summary>
    private sealed class SingleHandlerClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    /// <summary>
    /// The registry's bundle index and HTTP bundle route. The route's archive is content-addressed:
    /// its strong ETag is the generation of the bytes behind the version, and a request presenting the
    /// current tag is answered 304 with no body — the contract of the fleet registry's route.
    /// </summary>
    private sealed class FakeRegistry : HttpMessageHandler
    {
        private ImmutableList<string> fullDownloads = ImmutableList<string>.Empty;
        private ImmutableList<string> indexBundles = ImmutableList<string>.Empty;
        private int notModified;
        private int requests;

        public string Generation { get; set; } = "gen-0";
        public bool StatesTags { get; set; } = true;
        public ImmutableList<string> FullDownloads => fullDownloads;
        public ImmutableList<string> IndexBundles => indexBundles;
        public int NotModified => Volatile.Read(ref notModified);

        /// <summary>Requests to the bundle route (the index is not counted).</summary>
        public int Requests => Volatile.Read(ref requests);

        private string Tag => $"\"{Generation}\"";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            if (path == $"{PluginBundleClient.RoutePrefix}/index.json")
            {
                ImmutableInterlocked.Update(ref indexBundles, b => b.Add($"{Package}@{Version}"));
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
            if (path.StartsWith($"{PluginBundleClient.RoutePrefix}/{Package}/", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref requests);
                if (StatesTags && request.Headers.IfNoneMatch.Any(t => string.Equals(t.Tag, Tag, StringComparison.Ordinal)))
                {
                    Interlocked.Increment(ref notModified);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
                }
                ImmutableInterlocked.Update(ref fullDownloads, d => d.Add(Generation));
                // Not a bundle: the seeder adopts nothing from it, which is the point — the lane's
                // contract is WHEN it asks and what it judges; the adoption gates are the install's own.
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Encoding.UTF8.GetBytes("not a zip " + Generation)),
                };
                if (StatesTags)
                    response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue(Tag);
                return Task.FromResult(response);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
