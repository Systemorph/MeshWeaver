using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Reactive.Assertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 <b>A package's own NodeType failure is an ERROR ON THAT TYPE, never a refusal of the
/// platform roll</b>, unless the host declares otherwise.
///
/// <para>On this line the setting arrived together with #10268: the sweep now hears a failed compile
/// at once instead of timing out on its held stamp. A timeout never gates and a compile error does,
/// so without the setting that fix alone would have turned a slow roll into a refused one.</para>
///
/// <para>The first case is the whole of it on the real hosted warm-up, with the setting ABSENT; its
/// strict twin is the control that proves the same type would otherwise refuse the roll.</para>
/// </summary>
public class APackageFailureIsAnErrorNotARefusalTest(ITestOutputHelper output)
    : ABrokenPackageTypeOnANewImage(output)
{
    protected override string? RefuseReadiness => null;

    [Fact(Timeout = 300_000)]
    public async Task ATypeThatBuiltBeforeAndFailsNow_DoesNotRefuseTheRoll_ByDefault()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = await WarmUp(ct);

        gate.Phase.Should().Be(BakePhase.Complete, gate.Detail);
        gate.ReadinessGranted.Should().BeTrue("a package type's failure does not hold the platform roll");
        gate.Admission.Should().Be(MeshAdmission.Admitted);
        gate.Regressions.Should().BeEmpty();
        gate.Errored.Keys.Should().Contain(TypePath,
            "it had a working build to regress from and it FAILED: named as an error, not 'not evaluated'");
        gate.Errored[TypePath].Should().Contain("CS0246", "with what the compiler said");
        gate.Detail.Should().Contain(TypePath).And.Contain("roll proceeds",
            "non-blocking must not mean invisible: the health payload names the type");

        await Mesh.GetMeshNodeStream(TypePath)
            .Select(n => n?.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions))
            .Should().Within(TestTimeouts.CrossSilo)
            .Match(d => d?.CompilationStatus == CompilationStatus.Error
                        && d.CompilationError?.Contains("CS0246") == true,
                "the admitted pod publishes the held Error with its diagnostics", ct);
    }

    // ——— platform-level failures still refuse ————————————————————————————————————————————

    [Fact(Timeout = 60000)]
    public void ASweepThatCouldNotRun_StillRefuses_UnderTheDeclaredDefault()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var gate = new NodeTypeBakeGateState { GatesReadiness = true, PackageFailuresRefuseReadiness = false };
        gate.MarkRunning("enumerating dynamic NodeTypes");

        gate.MarkFaulted("the warm-up stream faulted before the sweep could finish");

        gate.Phase.Should().Be(BakePhase.Faulted);
        gate.ReadinessGranted.Should().BeFalse("nothing was verified — that is a platform failure, not a package's");
        gate.Admission.Should().Be(MeshAdmission.Refused);
    }

    // ——— the gate state: the declared default, and the strict option ———————————————————————

    [Fact(Timeout = 60000)]
    public void ACompileErrorOnAHealthyType_IsRecordedAsErrored_AndDoesNotGate()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var gate = new NodeTypeBakeGateState { GatesReadiness = true, PackageFailuresRefuseReadiness = false };
        gate.MarkRunning("enumerating dynamic NodeTypes");

        var watch = gate.MarkOutcome(new PreWarmOutcome("Edu/CourseCatalog", PreWarmStatus.CompileError, "error CS0246: The type 'Foo' could not be found")
        {
            WasHealthyBeforeBake = true,
            HasRegressionBaseline = true,
        });
        gate.MarkComplete("baked in 00:01:00 — compiled=3 alreadyBaked=0");

        watch.Should().BeFalse("nothing is held to watch for a recovery");
        gate.Phase.Should().Be(BakePhase.Complete);
        gate.ReadinessGranted.Should().BeTrue();
        gate.Errored["Edu/CourseCatalog"].Should().Contain("CS0246", "the diagnostic travels with the type's name");
        gate.Detail.Should().Contain("Edu/CourseCatalog").And.Contain("1 at Error");
    }

    [Fact(Timeout = 60000)]
    public void TheStrictOption_KeepsTheOriginalRefusal()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var gate = new NodeTypeBakeGateState { GatesReadiness = true, PackageFailuresRefuseReadiness = true };
        gate.MarkRunning("enumerating dynamic NodeTypes");

        gate.MarkOutcome(new PreWarmOutcome("Edu/CourseCatalog", PreWarmStatus.CompileError, "error CS0246"));
        gate.MarkComplete("baked");

        gate.Phase.Should().Be(BakePhase.Regressed);
        gate.ReadinessGranted.Should().BeFalse();
        gate.Errored.Should().BeEmpty();
    }

    [Fact(Timeout = 60000)]
    public void TheClassDefaultIsStrict_AndTheHostRegistrationDeclaresThePolicy()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        new NodeTypeBakeGateState().PackageFailuresRefuseReadiness.Should().BeTrue(
            "a state built directly keeps the strict reading, so existing unit pins stay meaningful");

        StateFor(null).PackageFailuresRefuseReadiness.Should().BeFalse("absent config = a package's failure is an Error, never a refusal");
        StateFor("false").PackageFailuresRefuseReadiness.Should().BeFalse();
        StateFor("true").PackageFailuresRefuseReadiness.Should().BeTrue("an explicit true restores the strict gate");

        static NodeTypeBakeGateState StateFor(string? value)
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(value is null
                    ? new Dictionary<string, string?>()
                    : new Dictionary<string, string?>
                    {
                        [NodeTypeBakeGateExtensions.PackageFailuresRefuseReadinessConfigKey] = value,
                    })
                .Build();
            return new ServiceCollection()
                .AddSingleton<IConfiguration>(config)
                .AddNodeTypeBakeGate(gatesReadiness: true)
                .BuildServiceProvider()
                .GetRequiredService<NodeTypeBakeGateState>();
        }
    }

    // ——— the Error outcome publication lands ———————————————————————————————————————————————

    [Fact(Timeout = 60000)]
    public void AnErrorStampHeldWhileTheSweepMeasures_IsReleasedOnAdmission_AndRefusedUnderStrict()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        foreach (var strict in new[] { false, true })
        {
            var gate = new NodeTypeBakeGateState { GatesReadiness = true, PackageFailuresRefuseReadiness = strict };
            var publication = new MeshPublicationGate([gate]);
            var written = 0;
            gate.MarkRunning("enumerating dynamic NodeTypes");

            // The compile of a broken type settles mid-sweep: its Error stamp is HELD.
            publication.Publish("NodeType compile stamp for Edu/CourseCatalog", () =>
                Observable.Defer(() =>
                {
                    written++;
                    return Observable.Return(Unit.Default);
                })).Subscribe();
            written.Should().Be(0, "held while the verdict is still forming");

            gate.MarkOutcome(new PreWarmOutcome("Edu/CourseCatalog", PreWarmStatus.CompileError, "error CS0246"));
            gate.MarkComplete("baked");
            publication.Reconsider();

            if (strict)
            {
                written.Should().Be(0, "strict: the refused pod writes nothing - the incident");
                publication.WithheldCount.Should().Be(1);
            }
            else
            {
                written.Should().Be(1, "the Error outcome reaches the mesh once the pod is admitted");
                publication.ReleasedCount.Should().Be(1);
            }
        }
    }
}

/// <summary>🚨 THE CONTROL — the same type on the same image with the strict setting declared.</summary>
public class APackageFailureRefusesTheRollWhenDeclaredTest(ITestOutputHelper output)
    : ABrokenPackageTypeOnANewImage(output)
{
    protected override string? RefuseReadiness => "true";

    [Fact(Timeout = 300_000)]
    public async Task ATypeThatBuiltBeforeAndFailsNow_RefusesTheRoll_WhenDeclared()
    {
        var gate = await WarmUp(TestContext.Current.CancellationToken);

        gate.Phase.Should().Be(BakePhase.Regressed, gate.Detail);
        gate.ReadinessGranted.Should().BeFalse("the host declared that a package's failure holds the roll");
        gate.Regressions.Keys.Should().Contain(TypePath);
    }
}

/// <summary>
/// The real hosted warm-up on an armed gate, over a type whose record names a working build of the
/// PREVIOUS image and whose source does not compile on this one.
/// </summary>
public abstract class ABrokenPackageTypeOnANewImage(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private readonly string id = "Broken" + Guid.NewGuid().ToString("N")[..8];

    /// <summary>The value of the setting, or null when the host declares nothing.</summary>
    protected abstract string? RefuseReadiness { get; }

    protected string TypePath => $"{TestPartition}/{id}";

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .ConfigureServices(services =>
            {
                services.AddNodeTypeBakeGate(gatesReadiness: true);
                // Layered ONTO the host configuration: replacing it would take every other key with it.
                var configured = services.LastOrDefault(d => d.ServiceType == typeof(IConfiguration));
                if (configured is not null)
                    services.Remove(configured);
                return services.AddSingleton<IConfiguration>(sp =>
                {
                    var configuration = new ConfigurationBuilder();
                    if (Materialise(configured, sp) is { } host)
                        configuration.AddConfiguration(host);
                    var own = ImmutableDictionary<string, string?>.Empty
                        .Add(DynamicTypePreWarmerHostedService.EnabledConfigKey, "true")
                        // The per-type wait of #10268, not the batch bake that normally precedes it.
                        .Add(DynamicTypePreWarmerHostedService.BatchBakeConfigKey, "false");
                    if (RefuseReadiness is { } declared)
                        own = own.Add(NodeTypeBakeGateExtensions.PackageFailuresRefuseReadinessConfigKey, declared);
                    return configuration.AddInMemoryCollection(own).Build();
                });
            });

    private static IConfiguration? Materialise(ServiceDescriptor? descriptor, IServiceProvider sp)
        => descriptor is null ? null
            : descriptor.ImplementationFactory is { } factory ? (IConfiguration)factory(sp)
            : descriptor.ImplementationInstance is IConfiguration instance ? instance
            : throw new InvalidOperationException(
                "The IConfiguration registration is neither a factory nor an instance, so this test "
                + "cannot layer onto it.");

    /// <summary>Seeds the type and runs the hosted warm-up exactly as a portal does, to its verdict.</summary>
    protected async Task<NodeTypeBakeGateState> WarmUp(CancellationToken ct)
    {
        var nodes = Mesh.ServiceProvider.GetRequiredService<IMeshService>();
        foreach (var node in new[]
                 {
                     new MeshNode("Main", $"{TypePath}/Source")
                     {
                         NodeType = "Code",
                         State = MeshNodeState.Active,
                         Content = new CodeConfiguration
                         {
                             Language = "csharp",
                             Code = $"public static class {id}Api {{ public static NoSuchType{id} Answer() => default!; }}",
                         },
                     },
                     new MeshNode(id, TestPartition)
                     {
                         NodeType = MeshNode.NodeTypePath,
                         Name = id,
                         State = MeshNodeState.Active,
                         Content = new NodeTypeDefinition
                         {
                             Configuration = "config => config",
                             CompilationStatus = CompilationStatus.Ok,
                             LatestAssemblyCollection = "assemblies",
                             LatestAssemblyPath = $"old/{id}.dll",
                             LatestAssemblyMvid = "0000aaaa0000aaaa",
                             LastCompiledVersion = 1,
                             CompiledFrameworkVersion = "c003e001",
                         },
                     },
                 })
            await nodes.CreateNode(node).Take(1)
                .Should().Within(TestTimeouts.Convergence).Emit($"{node.Path} exists before the pod starts", ct);

        using var lifetime = new StartedLifetime();
        using var service = new DynamicTypePreWarmerHostedService(
            Mesh.ServiceProvider, lifetime,
            Mesh.ServiceProvider.GetRequiredService<ILogger<DynamicTypePreWarmerHostedService>>());
        await service.StartAsync(ct);
        lifetime.Start();
        var gate = await Observable.Interval(TimeSpan.FromMilliseconds(100)).StartWith(0L)
            .Select(_ => Mesh.ServiceProvider.GetRequiredService<NodeTypeBakeGateState>())
            .Where(g => g.Phase is BakePhase.Complete or BakePhase.Regressed or BakePhase.Faulted)
            .Take(1)
            .Should().Within(TestTimeouts.CrossSilo * 3)
            .Emit("the warm-up reaches a verdict well inside one type's five-minute budget", ct);
        Output.WriteLine("{0}: {1}", gate.Phase, gate.Detail);
        return gate;
    }

    private sealed class StartedLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource started = new();
        private readonly CancellationTokenSource stopping = new();
        private readonly CancellationTokenSource stopped = new();

        public CancellationToken ApplicationStarted => started.Token;
        public CancellationToken ApplicationStopping => stopping.Token;
        public CancellationToken ApplicationStopped => stopped.Token;

        public void StopApplication() => stopping.Cancel();

        public void Start() => started.Cancel();

        public void Dispose()
        {
            started.Dispose();
            stopping.Dispose();
            stopped.Dispose();
        }
    }
}
