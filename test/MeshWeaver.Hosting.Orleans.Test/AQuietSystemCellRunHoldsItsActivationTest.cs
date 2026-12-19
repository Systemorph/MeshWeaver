using System;
using System.Collections.Concurrent;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Orleans.TestingHost;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// Memex#1268: a C# cell run that only the PLATFORM started (an hourly schedule runs it as System)
/// holds its Activity's grain activation while the script works — it is not retired under the run.
///
/// <para><b>The shape.</b> The hourly node-embedding backfill is a Code node the schedule executes as
/// System. Its Activity hub hosts the kernel, and the script works for up to fifteen minutes without
/// delivering anything to that hub. The activation had served nobody but the platform, so when its
/// last subscriber went — the activating read's cache mirror, released by the cache's idle sweep
/// after ten subscriber-free minutes — it was retired (#6623) under the running script: every run
/// for four days ended `kernelHostShutDown` about 11.5 minutes after it started.</para>
///
/// <para><b>The reproduction.</b> The script parks on a test-owned gate (<see cref="KernelRunGates"/>,
/// reached BY KEY as a delegate of framework types, exactly as the backfill script reaches its run);
/// the mirror's release is <see cref="IMeshNodeStreamCache.ReleaseIfUnwatched"/>, the event the idle
/// sweep ends in minus its ten-minute wait, as <see cref="AModuleReloadStepHoldsItsActivationTest"/>
/// drives it.</para>
/// </summary>
public class AQuietSystemCellRunHoldsItsActivationTest(ITestOutputHelper output) : OrleansMeshTestBase(output)
{
    /// <inheritdoc />
    protected override Type SiloConfiguratorType => typeof(KernelRunGateSiloConfigurator);

    private IMessageHub SiloMesh =>
        ((InProcessSiloHandle)Cluster.Silos[0]).SiloHost.Services.GetRequiredService<IMessageHub>();

    private const string Script =
        """
        using System;
        using System.Reactive.Linq;
        using Microsoft.Extensions.DependencyInjection;
        using MeshWeaver.Messaging;

        var gate = Mesh.ServiceProvider.GetRequiredKeyedService<Func<IMessageHub, IObservable<string>>>("kernel-run-hold-gate");
        var said = await gate(Mesh).FirstAsync();
        Console.WriteLine(said);
        """;

    /// <summary>
    /// 🚨 THE PIN. The Activity's last subscriber goes while the script is parked: the activation must
    /// not be retired under the run, and the released run then ends Succeeded. On unfixed code the
    /// Activity hub is disposed moments after the release and the first assertion fails. (That the
    /// deferred retirement is taken once the hold ends is #6623's own rule, pinned for a held step by
    /// <see cref="AModuleReloadStepHoldsItsActivationTest"/>; here the test's own read of the
    /// Activity keeps a subscriber, so this test does not assert it.)
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ARetirementDueDuringTheRun_WaitsForIt_AndTheRunSucceeds()
    {
        var ct = TestContext.Current.CancellationToken;
        var access = SiloMesh.ServiceProvider.GetRequiredService<AccessService>();
        var mesh = SiloMesh.ServiceProvider.GetRequiredService<IMeshService>();
        var gates = SiloServices().GetRequiredService<KernelRunGates>();
        var partition = $"kernelhold{Guid.NewGuid():N}"[..24];
        var codePath = $"{partition}/backfill";

        await access.RunAsSystem(() => mesh.CreateNode(MeshNode.FromPath(partition) with
            {
                Name = "A platform-owned partition",
                NodeType = "Markdown",
                State = MeshNodeState.Active,
            }).Take(1))
            .Should().Within(TestTimeouts.Convergence).Emit($"System writes {partition}", ct);
        await access.RunAsSystem(() => mesh.CreateNode(MeshNode.FromPath(codePath) with
            {
                Name = "A quiet scheduled script",
                NodeType = "Code",
                State = MeshNodeState.Active,
                Content = new CodeConfiguration
                {
                    Code = Script,
                    Language = "csharp",
                    IsExecutable = true,
                    ActivityParentPath = partition,
                },
            }).Take(1))
            .Should().Within(TestTimeouts.Convergence).Emit($"System writes {codePath}", ct);

        // Run AS SYSTEM, as the hourly schedule runs it.
        var ack = await access.RunAsSystem(() => SiloMesh.NodeOperationIssuingHub()
                .Observe(new ExecuteScriptRequest(), o => o.WithTarget(new Address(codePath)))
                .Take(1))
            .Should().Within(TestTimeouts.Convergence).Emit("the Code hub dispatches the run", ct);
        var response = (ack.Message as ExecuteScriptResponse)!;
        response.Should().NotBeNull();
        response.Success.Should().BeTrue(response.Error ?? "dispatch refused");
        var activityPath = response.ActivityLog!;
        Output.WriteLine($"Run → {activityPath}");

        await gates.Entered.Take(1).Should().Within(TestTimeouts.Convergence)
            .Emit("the script reaches its gate and parks there — the precondition for everything", ct);
        var activity = SiloMesh.GetHostedHub(new Address(activityPath), HostedHubCreation.Never);
        activity.Should().NotBeNull("the run executes on the Activity's own live hub");

        // The last subscriber goes WHILE the script works — the cache's idle sweep, without its wait.
        await ReleaseWhenUnwatched(SiloServices().GetRequiredService<IMeshNodeStreamCache>(), activityPath);

        await activity!.DisposalCompleted.Take(1).Should().NotEmit(TimeSpan.FromSeconds(3),
            $"{activityPath} is running a script: the run holds its activation, so the retirement that fell "
            + "due when its last subscriber left must wait for it — unheld, every hourly backfill run was "
            + "torn down `kernelHostShutDown` about 11.5 minutes in (Memex#1268)", ct);

        gates.Release("released by the test");

        var log = await access.RunAsSystem(() => SiloMesh.GetWorkspace().GetMeshNodeStream(activityPath)
                .Select(n => n?.ContentAs<ActivityLog>(SiloMesh.JsonSerializerOptions))
                .Where(l => l is not null && l.Status.IsTerminal())
                .Take(1))
            .Should().Within(TestTimeouts.Convergence).Emit("the released run settles its Activity", ct);
        log!.Status.Should().Be(ActivityStatus.Succeeded,
            string.Join(" | ", log.Messages.ConvertAll(m => m.Message)));
    }

    private static Task ReleaseWhenUnwatched(IMeshNodeStreamCache cache, string path) =>
        Observable.Interval(TimeSpan.FromMilliseconds(50)).StartWith(0L)
            .Select(_ => cache.ReleaseIfUnwatched(path))
            .Where(released => released)
            .Take(1)
            .Should().Within(TestTimeouts.Convergence).Emit(
                $"the mirror of {path} has no reader left",
                TestContext.Current.CancellationToken);
}

/// <summary>
/// The gate the test's script parks on. Instance state on a singleton the silo's mesh owns — never
/// static — so it dies with the cluster.
/// </summary>
public sealed class KernelRunGates
{
    private readonly AsyncSubject<string> gate = new();
    private readonly ReplaySubject<Unit> entered = new();

    /// <summary>Emits once a script has reached the gate.</summary>
    public IObservable<Unit> Entered => entered;

    /// <summary>Opens the gate: every parked script continues with <paramref name="said"/>.</summary>
    public void Release(string said)
    {
        gate.OnNext(said);
        gate.OnCompleted();
    }

    /// <summary>The gate a script awaits — cold: it signals arrival on subscribe.</summary>
    internal IObservable<string> Parked() =>
        Observable.Defer(() =>
        {
            entered.OnNext(Unit.Default);
            return gate.AsObservable();
        });
}

/// <summary>The stock silo plus the keyed gate the test's script resolves.</summary>
public class KernelRunGateSiloConfigurator : SharedSiloConfigurator
{
    /// <inheritdoc />
    protected override MeshBuilder ConfigureAdditional(MeshBuilder builder) =>
        builder.ConfigureServices(services =>
        {
            services.AddSingleton<KernelRunGates>();
            services.AddKeyedSingleton<Func<IMessageHub, IObservable<string>>>("kernel-run-hold-gate",
                (sp, _) => _ => sp.GetRequiredService<KernelRunGates>().Parked());
            return services;
        });
}
