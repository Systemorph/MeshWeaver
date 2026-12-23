using System;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Plugin.Packaging;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// The uninstall closes the package root's live hub on the process that RUNS it, in both phases, and the root
/// is not served afterwards (MeshWeaver#9954). The uninstall runs on its request node's own hub, and a hub's
/// services name that hub as "the" message hub: the lookup searched the request's own, empty collection,
/// closed nothing and still reported the process as done. So this test goes through the real executor; a
/// teardown called on the mesh hub cannot see the defect. The other replicas are covered by
/// <c>ARemovedPartitionIsGoneOnEveryReplicaTest</c>.
/// </summary>
public class APackageRootIsNotServedAfterPhaseTwoTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string PackageId = "ServedAfterUninstall";
    private const string Requester = "someone";

    private readonly string moduleRoot = Path.Combine(Path.GetTempPath(), "mw-9954-" + Guid.NewGuid().ToString("N")[..8]);

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) => base.ConfigureMesh(builder)
        .AddPluginCatalog()
        .ConfigureServices(services => services
            .AddSingleton(_ => new ModuleLandingService(null, EnsureDirectory(moduleRoot), null, beforeProjecting: null)));

    private static string EnsureDirectory(string path)
    {
        Directory.CreateDirectory(path);
        return path;
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        try
        {
            Directory.Delete(moduleRoot, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a leftover temporary folder must not fail the test.
        }
    }

    private AccessService Access => Mesh.ServiceProvider.GetRequiredService<AccessService>();

    private async Task Installed(string id, CancellationToken ct)
    {
        var record = MeshNode.FromPath($"{PackageInstaller.InstalledPartition}/{id}") with
        {
            NodeType = PackageInstaller.PackageNodeType,
            Name = id,
            State = MeshNodeState.Active,
            Content = new PackageManifest { Id = id, Name = id, Source = "Plugins", Version = "1.0.0", TargetPartition = id },
        };
        await InstallRecordGate.Write(Mesh, record, PackageRecordWriteIntent.CreateAllowed, NullLogger.Instance)
            .Timeout(TestTimeouts.Convergence).Await(ct);
        await Access.RunAsSystem(() => NodeFactory.CreateOrUpdateNode(
                MeshNode.FromPath(id) with { NodeType = "Markdown", Name = id, State = MeshNodeState.Active }))
            .Timeout(TestTimeouts.Convergence).Await(ct);
    }

    private Task<PackageUninstallRequest> ReadRequest(string path, Func<PackageUninstallRequest, bool> until, CancellationToken ct) =>
        Access.RunAsSystem(() => Mesh.GetMeshNodeStream(path))
            .Select(n => n.ContentAs<PackageUninstallRequest>(Mesh.JsonSerializerOptions))
            .OfType<PackageUninstallRequest>()
            .Where(until)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

    private static string Describe(PackageUninstallRequest request) =>
        $"status '{request.Status}'; failure: {request.Failure}; log: {string.Join(" | ", request.Log)}";

    /// <summary>
    /// What a read of the root answered. No answer in time is its own word, never "not served": a slow read
    /// must not pass for a removed page.
    /// </summary>
    private static Task<string> Answer(IObservable<MeshNode> read, CancellationToken ct) =>
        read.Take(1)
            .Select(node => $"served ({node.NodeType}, {node.State})")
            .DefaultIfEmpty("ended without a node")
            .Timeout(TestTimeouts.Convergence)
            .Catch((Exception ex) => Observable.Return(ex is TimeoutException ? "NO ANSWER: " + ex.Message : $"{ex.GetType().Name}: {ex.Message}"))
            .Await(ct);

    /// <summary>Reads the root as a visitor does and returns the live hub that served it.</summary>
    private async Task<IMessageHub> VisitedRootHub(CancellationToken ct)
    {
        await Access.RunAsSystem(() => Mesh.GetMeshNodeStream(PackageId))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        return Assert.Single(Mesh.ServiceProvider.GetRequiredService<HostedHubsCollection>().Hubs,
            h => h.RunLevel == MessageHubRunLevel.Started
                 && string.Equals(ActivationRecycle.PathOf(h), PackageId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The stream cache lets go of a removed partition's nodes by itself, whatever their hubs do. Checked on
    /// its own because the closing hub ends the same stream a few milliseconds later, which hid this half.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ARemovedPartition_LeavesNoNodeStreamInTheCache()
    {
        var ct = TestContext.Current.CancellationToken;
        const string neighbour = PackageId + "Neighbour";
        string[] removed = [PackageId, PackageId + "/Guide"];
        var cache = Assert.IsType<MeshNodeStreamCache>(Mesh.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>());
        foreach (var path in removed.Append(neighbour))
        {
            await Access.RunAsSystem(() => NodeFactory.CreateOrUpdateNode(
                    MeshNode.FromPath(path) with { NodeType = "Markdown", Name = path, State = MeshNodeState.Active }))
                .Timeout(TestTimeouts.Convergence).Await(ct);
            await Access.RunAsSystem(() => Mesh.GetMeshNodeStream(path)).FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
            Assert.True(cache.IsReadStreamLive(path), $"the precondition: the stream of {path} is cached");
        }

        cache.InvalidatePartition(PackageId);

        foreach (var path in removed)
            Assert.False(cache.IsReadStreamLive(path), $"the cache still answers for {path}");
        Assert.True(cache.IsReadStreamLive(neighbour), "a partition whose name merely starts the same is left alone");
    }

    /// <summary>Both phases close the root's hub, and nobody is served the root once phase 2 is done.</summary>
    [Fact(Timeout = 240_000)]
    public async Task TheUninstall_ClosesTheRootsHub_AndTheRootIsNotServedAfterwards()
    {
        var ct = TestContext.Current.CancellationToken;
        await Installed(PackageId, ct);
        var beforePhaseOne = await VisitedRootHub(ct);

        var ticket = await PackageUninstall.Request(Mesh,
                new PackageUninstallRequest { Package = PackageId, Reason = "test", RequestedBy = Requester })
            .Timeout(TestTimeouts.Convergence).Await(ct);
        Assert.NotNull(ticket.Path);
        var awaiting = await ReadRequest(ticket.Path,
            r => r.Status == PackageUninstallStatus.AwaitingConfirmation || PackageUninstallStatus.IsTerminal(r.Status), ct);
        Assert.True(awaiting.Status == PackageUninstallStatus.AwaitingConfirmation, Describe(awaiting));
        // Asserted when the phase says it is done: no wait, no retry.
        Assert.True(beforePhaseOne.RunLevel == MessageHubRunLevel.Dead,
            $"phase 1 left the root's hub at {beforePhaseOne.RunLevel}; {Describe(awaiting)}");

        // The data is retained, so a visitor between the phases opens the root again.
        var beforePhaseTwo = await VisitedRootHub(ct);

        var confirmation = await PackageUninstall.Confirm(Mesh, ticket.Path, awaiting.ConfirmationRequired ?? "", Requester)
            .Timeout(TestTimeouts.Convergence).Await(ct);
        Assert.True(confirmation.Accepted, confirmation.Refusal ?? "the confirmation was not recorded");
        var done = await ReadRequest(ticket.Path, r => PackageUninstallStatus.IsTerminal(r.Status), ct);
        Assert.True(done.Status == PackageUninstallStatus.Done, Describe(done));
        Assert.True(beforePhaseTwo.RunLevel == MessageHubRunLevel.Dead,
            $"phase 2 left the root's hub at {beforePhaseTwo.RunLevel}; {Describe(done)}");

        Assert.Contains("No node found", await Answer(Access.RunAsSystem(() => Mesh.GetMeshNodeStream(PackageId)), ct));
        Access.SetCircuitContext(TestUsers.Admin);
        Assert.Contains("No node found", await Answer(Mesh.GetMeshNodeStream(PackageId), ct));
    }
}
