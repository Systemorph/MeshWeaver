using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Plugin.Packaging;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// A module reload that asked for a restart must notice when the module goes live without it. The
/// self-updater's own check swaps what is pending in its process, which writes nothing on the request:
/// the module was serving on every replica while the request went on reading <c>AwaitingRestart</c>.
/// Real mesh, landing service, module registry, executor and agent; only the request's restart stamp is
/// written by the test.
/// </summary>
public class ALiveSwapAnswersAReloadWaitingForItsRestartTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private static readonly string Module = typeof(BundleReader).Assembly.GetName().Name!;

    private readonly string moduleRoot = Path.Combine(Path.GetTempPath(), "mw-live-" + Guid.NewGuid().ToString("N")[..8]);

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
    {
        Directory.CreateDirectory(moduleRoot);
        return base.ConfigureMesh(builder)
            .AddPluginCatalog()
            .ConfigureServices(services => services.AddSingleton(new ModuleLandingService(null, moduleRoot, null)))
            .ConfigureDefaultNodeHub(config => config.AddDeliveryPipeline(pipeline => pipeline.AddPipeline((delivery, ct, next) =>
            {
                if (delivery.Message is not PatchDataRequest
                    || !pipeline.Hub.Address.ToString().StartsWith(ModuleReloadRequest.Namespace + "/", StringComparison.OrdinalIgnoreCase)
                    || Interlocked.Decrement(ref writesToRefuse) < 0)
                    return next(delivery, ct);
                refused.OnNext(pipeline.Hub.Address.ToString());
                pipeline.Hub.Post(new PatchDataResponse(false, 0) { Error = "refused by the test" }, o => o.ResponseFor(delivery));
                return Observable.Return(delivery.Processed());
            })));
    }

    // How many writes a request's owner still refuses, and where it refused one.
    private int writesToRefuse;
    private readonly ReplaySubject<string> refused = new();

    private ModuleContexts Contexts => Mesh.ServiceProvider.GetRequiredService<ModuleContexts>();
    private AccessService Access => Mesh.ServiceProvider.GetRequiredService<AccessService>();

    /// <summary>Lands the module at <paramref name="version"/> and answers its generation leaf. A trailing
    /// byte keeps the assembly loadable and gives each version its own generation.</summary>
    private async Task<string> Land(string version, byte trailer, CancellationToken ct)
    {
        byte[] bytes = [.. File.ReadAllBytes(typeof(BundleReader).Assembly.Location), trailer];
        await Mesh.ServiceProvider.GetRequiredService<ModuleLandingService>()
            .LandModule(Module, [(Module + ".dll", bytes)], version: version)
            .Timeout(TestTimeouts.Convergence).Await(ct);
        var head = ModuleActivationSidecar.Read(moduleRoot).Entries.Single(e => e.Name == Module);
        Assert.Equal(version, head.Version);
        return head.Directory!;
    }

    private void Serve(string leaf) =>
        Contexts.Commit(Contexts.Load(Path.Combine(moduleRoot, "modules", leaf, Module + ".dll")));

    private Task<ModuleReloadRequest> Request(string path, Func<ModuleReloadRequest, bool> until, CancellationToken ct) =>
        Access.RunAsSystem(() => Mesh.GetMeshNodeStream(path))
            .Select(n => n.ContentAs<ModuleReloadRequest>(Mesh.JsonSerializerOptions))
            .OfType<ModuleReloadRequest>()
            .Where(until)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

    /// <summary>A request for 2.0.0 that waits for the restart it asked for.</summary>
    private async Task<string> WaitingForRestart(string id, CancellationToken ct)
    {
        await Access.RunAsSystem(() => NodeFactory.CreateNode(new MeshNode(id, ModuleReloadRequest.Namespace)
        {
            Name = "Reload", NodeType = ModuleReloadRequest.NodeType, State = MeshNodeState.Active,
            Content = new ModuleReloadRequest
            {
                Module = Module, Reason = "test", RequestedBy = "test",
                Status = ModuleReloadStatus.AwaitingRestart, Activation = ModuleReloadActivation.Restart,
                RestartRequestedAt = DateTimeOffset.UtcNow,
                Items = [new ModuleReloadItem { Module = Module, RunningVersion = "1.0.0", TargetVersion = "2.0.0" }],
            },
        })).Timeout(TestTimeouts.Convergence).Await(ct);
        return ModuleReloadRequest.Namespace + "/" + id;
    }

    /// <summary>The report's write is refused once: the replica reports again at the next change it hears.</summary>
    [Fact(Timeout = 240_000)]
    public async Task AReportThatCouldNotBeWritten_IsSentAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var before = await Land("1.0.0", 1, ct);
        Serve(before);
        var next = await Land("2.0.0", 2, ct);
        var path = await WaitingForRestart("report-refused-once", ct);

        Volatile.Write(ref writesToRefuse, 1);
        Serve(next);
        Assert.Equal(path, await refused.FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct));
        // Control: the refused report is not on the request.
        Assert.Empty((await Request(path, _ => true, ct)).Replicas);

        // The next changes this process hears. It ends on 2.0.0, and the owner takes writes again.
        Serve(before);
        Serve(next);

        var done = await Request(path, r => ModuleReloadStatus.IsTerminal(r.Status), ct);
        Assert.Equal(ModuleReloadStatus.Done, done.Status);
        Assert.Equal("2.0.0", Assert.Single(done.Replicas.Values).Loaded[Module]);
    }

    /// <summary>The module changes right after the reading that decided to report: the report states that reading.</summary>
    [Fact(Timeout = 240_000)]
    public async Task AReport_StatesTheReadingItWasDecidedOn()
    {
        var ct = TestContext.Current.CancellationToken;
        var before = await Land("1.0.0", 1, ct);
        Serve(before);
        var next = await Land("2.0.0", 2, ct);
        var path = await WaitingForRestart("changed-after-the-reading", ct);
        var readings = 0;
        var agent = new ModuleReloadAgent
        {
            StartedAt = DateTimeOffset.UtcNow.AddHours(-1),
            LoadedGenerations = () => ImmutableDictionary<string, string>.Empty
                .Add(Module, Interlocked.Increment(ref readings) == 1 ? next : before),
        };

        await agent.Handle(Mesh, path, null).DefaultIfEmpty().Timeout(TestTimeouts.Convergence).Await(ct);

        var done = await Request(path, r => ModuleReloadStatus.IsTerminal(r.Status), ct);
        Assert.Equal(ModuleReloadStatus.Done, done.Status);
        Assert.Equal("2.0.0", Assert.Single(done.Replicas.Values).Loaded[Module]);
    }

    [Fact(Timeout = 240_000)]
    public async Task AModuleSwappedInWhileTheRequestWaits_CompletesIt()
    {
        var ct = TestContext.Current.CancellationToken;
        Serve(await Land("1.0.0", 1, ct));
        var next = await Land("2.0.0", 2, ct);
        var path = await WaitingForRestart("waiting-for-restart", ct);

        // Control: another change of the served modules, this one still on 1.0.0, answers nothing.
        Serve(ModuleActivationSidecar.Read(moduleRoot).Entries.Single(e => e.Name == Module).PreviousDirectory!);
        // The agent is asked directly and to its end, so the reading is not of a change it has yet to hear.
        await Mesh.ServiceProvider.GetRequiredService<ModuleReloadAgent>().Handle(Mesh, path, null)
            .DefaultIfEmpty().Timeout(TestTimeouts.Convergence).Await(ct);
        Assert.Empty((await Request(path, _ => true, ct)).Replicas);

        Serve(next);

        var done = await Request(path, r => ModuleReloadStatus.IsTerminal(r.Status), ct);
        Assert.Equal(ModuleReloadStatus.Done, done.Status);
        Assert.Equal("2.0.0", Assert.Single(done.Replicas.Values).Loaded[Module]);
        // The instance report reads the same source, and the domain alone cannot name the version now.
        Assert.Equal(next, Mesh.ServiceProvider.GetRequiredService<ModuleReloadAgent>().LoadedGenerations()[Module]);
    }

    [Fact]
    public void AnOlderProcess_CountsOnlyOnceItLoadsEveryTarget()
    {
        var restart = DateTimeOffset.UtcNow;
        ModuleReloadRequest With(string loaded, DateTimeOffset reportedAt) => new()
        {
            Reason = "r", Status = ModuleReloadStatus.AwaitingRestart, RestartRequestedAt = restart,
            Items = [new ModuleReloadItem { Module = "M", TargetVersion = "2.0.0" }],
            Replicas = ImmutableDictionary<string, ModuleReloadReplica>.Empty.Add("old", new ModuleReloadReplica
            {
                Process = "old", StartedAt = restart.AddHours(-1), ReportedAt = reportedAt,
                Loaded = ImmutableDictionary<string, string>.Empty.Add("M", loaded),
            }),
        };

        Assert.True(ModuleReload.Evaluate(With("2.0.0", restart.AddMinutes(2)), _ => true, ["old"])!.Loaded);
        Assert.Null(ModuleReload.Evaluate(With("1.0.0", restart.AddMinutes(2)), _ => true, ["old"]));
        Assert.Null(ModuleReload.Evaluate(With("2.0.0", restart.AddMinutes(2)), _ => true, ["old", "another"]));
    }

    /// <summary>#9206: a process's earlier report, added again after its later one, leaves the later one in place.</summary>
    [Fact]
    public void AnEarlierReportAddedLast_LeavesTheLaterOne()
    {
        var at = DateTimeOffset.UtcNow;
        var earlier = new ModuleReloadReplica { Process = "p", ReportedAt = at, SwapFailure = "failed" };
        var later = new ModuleReloadReplica { Process = "p", ReportedAt = at.AddSeconds(1) };

        var request = ModuleReloadAgent.WithReport(ModuleReloadAgent.WithReport(new ModuleReloadRequest(), later), earlier);
        request.Replicas["p"].Should().Be(later);
        ModuleReloadAgent.WithReport(request, earlier with { Process = "q" }).Replicas.Should().HaveCount(2);
    }
}
