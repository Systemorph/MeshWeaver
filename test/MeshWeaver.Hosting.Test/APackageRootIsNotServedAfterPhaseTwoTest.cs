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
/// 🚨 <b>A package root is not served after uninstall phase 2</b> (MeshWeaver#9954). On the public instance
/// three packages answered phase 2 <c>Done</c> / <c>tornDown</c> while <c>get</c> and an anonymous GET of the
/// package ROOT still returned the node.
///
/// <para>This test is the reading that tells the candidate causes apart: it activates the root's per-node hub
/// (the control proves the mesh hub hosts it), runs phase 1 and phase 2 through the real executor, and then
/// requires (1) that this very hub is disposed by the uninstall and (2) that the root is not served to a
/// system reader and to a signed-in reader. It claims nothing until it has run: a red result on (1) names the
/// uninstall's hub closing, a red result on (2) with (1) green names a cache that outlives the hub.</para>
///
/// <para>Not covered yet: the anonymous reader and the sitemap lines.</para>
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

    /// <summary>Whether a read of the root is ANSWERED with a live node. A read that errors or never answers is "not served".</summary>
    private static async Task<bool> IsServed(IObservable<MeshNode> read, CancellationToken ct)
    {
        try
        {
            var node = await read.Take(1).Timeout(TestTimeouts.Convergence).Await(ct);
            return node is not null && node.State != MeshNodeState.Deleted && !string.IsNullOrEmpty(node.NodeType);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    [Fact(Timeout = 240_000)]
    public async Task ThePackageRootsHub_IsClosedByTheUninstall_AndTheRootIsNotServedAfterPhaseTwo()
    {
        var ct = TestContext.Current.CancellationToken;
        await Installed(PackageId, ct);

        // The root is read once, as the report's reader did: its per-node hub is activated and stays hosted.
        var served = await Access.RunAsSystem(() => Mesh.GetMeshNodeStream(PackageId))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        Assert.NotNull(served);

        // CONTROL: the mesh hub hosts a hub for the root. Without it nothing below proves anything.
        var hosted = Mesh.ServiceProvider.GetService<HostedHubsCollection>();
        Assert.NotNull(hosted);
        var rootHub = hosted.Hubs.FirstOrDefault(h =>
            string.Equals(ActivationRecycle.PathOf(h), PackageId, StringComparison.OrdinalIgnoreCase));
        if (rootHub is null)
            Assert.Fail("CONTROL: the mesh hub hosts no hub for the package root after it was read; hosted hubs: "
                        + string.Join(", ", hosted.Hubs.Select(ActivationRecycle.PathOf).Take(30)));

        // Phase 1.
        var ticket = await PackageUninstall.Request(Mesh,
                new PackageUninstallRequest { Package = PackageId, Reason = "test", RequestedBy = Requester })
            .Timeout(TestTimeouts.Convergence).Await(ct);
        Assert.NotNull(ticket.Path);
        var requestPath = ticket.Path!;
        var awaiting = await ReadRequest(requestPath,
            r => r.Status == PackageUninstallStatus.AwaitingConfirmation || PackageUninstallStatus.IsTerminal(r.Status), ct);
        Assert.True(awaiting.Status == PackageUninstallStatus.AwaitingConfirmation, Describe(awaiting));

        // Phase 2.
        var confirmation = await PackageUninstall.Confirm(Mesh, requestPath, awaiting.ConfirmationRequired ?? "", Requester)
            .Timeout(TestTimeouts.Convergence).Await(ct);
        Assert.True(confirmation.Accepted, confirmation.Refusal ?? "the confirmation was not recorded");
        var done = await ReadRequest(requestPath, r => PackageUninstallStatus.IsTerminal(r.Status), ct);
        Assert.True(done.Status == PackageUninstallStatus.Done, Describe(done));

        // (1) The hub the root was served from is disposed by the uninstall.
        var disposed = true;
        try
        {
            await rootHub.DisposalCompleted.LastOrDefaultAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        }
        catch (Exception ex) when (ex is TimeoutException || ex.InnerException is TimeoutException)
        {
            disposed = false;
        }
        Assert.True(disposed,
            $"the hub of the package root at '{PackageId}' was never disposed by the uninstall (RunLevel={rootHub.RunLevel}); {Describe(done)}");

        // (2) Nobody is served the root afterwards.
        Assert.False(await IsServed(Access.RunAsSystem(() => Mesh.GetMeshNodeStream(PackageId)), ct),
            "the package root is still served to a SYSTEM reader after phase 2 reported Done");
        Access.SetCircuitContext(TestUsers.Admin);
        Assert.False(await IsServed(Mesh.GetMeshNodeStream(PackageId), ct),
            "the package root is still served to a SIGNED-IN reader after phase 2 reported Done");
    }
}
