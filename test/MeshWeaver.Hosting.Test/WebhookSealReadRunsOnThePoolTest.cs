using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.GitSync;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Reactive.Assertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// Issue #8791 — a silo stop on the public instance (2026-12-09 03:05Z) waited out the whole 30 s
/// IoPool join. The leaf still holding its admission region was
/// <c>ModuleLandingService.GetActivation → delivering its result or terminal to the subscriber</c>, and
/// the stack the teardown read from a dump of the process named the subscriber that blocked:
/// <c>GitHubWebhookProcessor.MatchingSyncTargets</c> calling <c>SealedPublicationIndex.NewerLineThan</c>
/// → <c>ReleasesOf</c> → <c>ReadMarker</c> → <c>File.ReadAllText</c>, stuck closing a file handle on
/// the bundle share.
///
/// <para><b>The defect.</b> The webhook fan-out read the publication seal (<c>ReadingFor</c> and
/// <c>NewerLineThan</c>, a walk of marker files on a network share) INLINE in a <c>Select</c>, so the
/// blocking I/O ran on whichever thread delivered the config query — inside another leaf's admission
/// region, with no cancellation token, where the pool's cancel cannot reach it. The activity path
/// (<c>GitHubActivityExtensions.PlanRequestedImport</c>) already read the same two values through a
/// cancellable <see cref="IoPoolNames.FileSystem"/> leaf; the webhook path now does the same.</para>
///
/// <para><b>Negative control, measured:</b> with the inline reads restored, the FileSystem pool admits
/// nothing for a delivery and the assertion fails.</para>
/// </summary>
public class WebhookSealReadRunsOnThePoolTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private readonly string publishedRoot = Path.Combine(
        Path.GetTempPath(), "mw-webhook-seal-pool-" + Guid.NewGuid().ToString("N")[..12]);

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
    {
        var sourceDirectory = Path.Combine(publishedRoot, PrebuiltAssemblySeeder.LiveFrameworkMvid, "plugins");
        Directory.CreateDirectory(sourceDirectory);
        File.WriteAllText(
            Path.Combine(sourceDirectory, SealedPublicationIndex.RepositoryMarkerFileName), "test/seal-on-pool");
        File.WriteAllText(
            Path.Combine(sourceDirectory, SealedPublicationIndex.SourceCommitMarkerFileName),
            "24c2d024b1f25e84a9c98525cfb543d3cbb79fda");
        File.WriteAllText(
            Path.Combine(sourceDirectory, ShippedPrebuiltBundles.CompletionSentinelFileName), string.Empty);

        return base.ConfigureMesh(builder)
            .AddGitHubSyncTypes()
            .ConfigureServices(services =>
            {
                services.AddGitHubSyncServices();
                // Layer the published root ONTO the host's configuration, never replace it.
                var configured = services.LastOrDefault(d => d.ServiceType == typeof(IConfiguration));
                if (configured is not null)
                    services.Remove(configured);
                return services.AddSingleton<IConfiguration>(sp =>
                {
                    var config = new ConfigurationBuilder();
                    if (configured?.ImplementationFactory is { } factory)
                        config.AddConfiguration((IConfiguration)factory(sp));
                    else if (configured?.ImplementationInstance is IConfiguration instance)
                        config.AddConfiguration(instance);
                    return config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        [ShippedPrebuiltBundles.PublishedRootConfigKey] = publishedRoot,
                    }).Build();
                });
            });
    }

    [Fact(Timeout = 120_000)]
    public async Task AWebhookDelivery_ReadsTheSealOnACancellableFileSystemLeaf_NeverOnTheDeliveringThread()
    {
        var ct = TestContext.Current.CancellationToken;
        var fileSystem = (IoPool)Mesh.ServiceProvider.GetRequiredService<IoPoolRegistry>().Get(IoPoolNames.FileSystem);
        var processor = Mesh.ServiceProvider.GetRequiredService<GitHubWebhookProcessor>();

        var before = fileSystem.AdmissionsCompleted;
        var triggered = await processor
            .TriggerSyncAtCommit(new RepoIdentity("test", "seal-on-pool"), "main",
                "3a2556b0ffeeddccbbaa99887766554433221100", GitHubWebhookProcessor.SyncTrigger.Reconcile)
            .Timeout(TestTimeouts.Convergence)
            .Await(ct);

        triggered.Should().Be(0, "no sync source targets this repository, so nothing imports");
        (fileSystem.AdmissionsCompleted - before).Should().BeGreaterThanOrEqualTo(1,
            "the seal walk is blocking file I/O on the bundle share: it runs on a cancellable FileSystem "
            + "leaf, never inline on the thread that delivered the config query (#8791)");
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        try { Directory.Delete(publishedRoot, recursive: true); }
        catch (IOException) { /* best effort: a temp directory */ }
    }
}
