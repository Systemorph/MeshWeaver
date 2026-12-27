using System;
using System.Collections.Immutable;
using System.IO;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Compiler.Pipeline.Test;

/// <summary>
/// MeshWeaver#10347: the untracked-module gate parked a type whose build this process had adopted,
/// because the type's sources had not landed yet.
///
/// <para>A type activated ahead of the sources it declares publishes the fold of an EMPTY source set
/// as its live fingerprint. That value differs from every bundle's. The owner's stamp and the seeder
/// both read it as "nothing to compare yet" (#4208); the adoption ledger read it as "the source moved
/// past the adopted bytes", so the gate judged the type as if nothing had been adopted.</para>
///
/// <para><b>The order, with production parts only.</b> The process is not admitted yet, as every
/// portal is while it boots, so the seeder records the adoption and its stamp on the shared record is
/// held. The record therefore names no build this process can run, and an ordinary release request
/// flips it Pending. The real sources watcher has already published the empty set.</para>
/// </summary>
public class AnAdoptionCoversTheTypeWhileItsSourcesHaveNotLandedTest(ITestOutputHelper output)
    : MonolithMeshTestBase(output)
{
    private const string TypePath = "untracked/Widget";

    private readonly GateVerdicts verdicts = new();

    private MeshAdmission admission = MeshAdmission.Provisional;

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder).ConfigureServices(services =>
        {
            services.AddSingleton<ILoggerProvider>(verdicts);
            services.AddSingleton<IPartitionSourceTracking>(new TracksNothing());
            services.AddSingleton<IMeshAdmissionAuthority>(new LiveAdmission(() => admission));
            return services;
        });

    private NodeTypeCompileParkRegistry Parks =>
        Mesh.ServiceProvider.GetRequiredService<NodeTypeCompileParkRegistry>();

    private NodeTypeAdoptionRegistry Adoptions =>
        Mesh.ServiceProvider.GetRequiredService<NodeTypeAdoptionRegistry>();

    private AccessService Access => Mesh.ServiceProvider.GetRequiredService<AccessService>();

    private static MeshNode SourceNode() => new("widget", $"{TypePath}/Source")
    {
        NodeType = "Code",
        Name = "widget",
        State = MeshNodeState.Active,
        Content = new CodeConfiguration
        {
            Language = "csharp",
            Code = "public static class WidgetFixture { public static int N() => 7; }",
        },
    };

    private Task<NodeTypeDefinition?> Record(Func<NodeTypeDefinition, bool> state, string because)
        => Mesh.GetMeshNodeStream(TypePath)
            .Select(n => n?.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions))
            .Should().Within(TestTimeouts.CrossSilo)
            .Match(d => d is not null && state(d), because, TestContext.Current.CancellationToken);

    [Fact]
    public async Task AnAdoptedType_WhoseSourcesHaveNotLanded_IsNotParked_AndServesOnceAdmitted()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var bytes = await File.ReadAllBytesAsync(
            typeof(AnAdoptionCoversTheTypeWhileItsSourcesHaveNotLandedTest).Assembly.Location, cancellationToken);

        // The seeder reserves the type before it touches it, so nothing kicks a build meanwhile.
        var reservation = Adoptions.Reserve(TypePath);
        try
        {
            using (Access.ImpersonateAsSystem())
                await Mesh.ServiceProvider.GetRequiredService<IMeshService>()
                    .CreateNode(MeshNode.FromPath(TypePath) with
                    {
                        Name = "Widget",
                        NodeType = MeshNode.NodeTypePath,
                        State = MeshNodeState.Active,
                        // A module's type as the previous platform build left it.
                        Content = new NodeTypeDefinition
                        {
                            Configuration = "config => config",
                            CompilationStatus = CompilationStatus.Ok,
                            CompiledFrameworkVersion = "a-framework-of-the-previous-platform",
                            AdoptedSourceFingerprint = "previousbundle00",
                            BuildProvenance = BuildProvenance.AdoptedVerified,
                        },
                    })
                    .Should().Within(TestTimeouts.Convergence).Emit(cancellationToken: cancellationToken);
            await Record(
                d => string.Equals(d.CurrentSourceFingerprint, NodeTypeSourceFingerprint.EmptySourceSet, StringComparison.Ordinal),
                "the premise: the sources watcher itself published the fold of an empty source set");

            var outcome = await PrebuiltAssemblySeeder.SeedDetailed(
                    Mesh, TypePath, bytes, pdbBytes: null,
                    frameworkMvid: PrebuiltAssemblySeeder.LiveFrameworkMvid, logger: null, dependencies: null,
                    sourceFingerprint: NodeTypeSourceFingerprint.Compute([SourceNode()], TypePath))
                .Should().Within(TestTimeouts.WriteConvergence).Emit(cancellationToken: cancellationToken);
            outcome.Should().Be(PrebuiltAssemblySeeder.SeedOutcome.Adopted, "the premise: this process adopted a build");
        }
        finally
        {
            reservation.Dispose();
        }

        using (Access.ImpersonateAsSystem())
            await Mesh.GetMeshNodeStream(TypePath)
                .Update<NodeTypeDefinition>(d => d with { RequestedReleaseAt = DateTimeOffset.UtcNow })
                .Should().Within(TestTimeouts.Convergence).Emit(cancellationToken: cancellationToken);

        var verdict = await verdicts.For(TypePath)
            .Should().Within(TestTimeouts.CrossSilo).Emit(cancellationToken: cancellationToken);
        verdict.Should().NotContain("PARKING",
            "this process adopted a build for the type; that its sources have not landed yet is no "
            + "evidence that they moved past that build");
        Parks.IsParked(TypePath).Should().BeFalse();

        // The boot finishes: the held stamp is released, and the type serves the adopted build.
        admission = MeshAdmission.Admitted;
        Mesh.ServiceProvider.GetRequiredService<MeshPublicationGate>().Reconsider();
        var served = await Record(
            d => d.CompilationStatus is CompilationStatus.Ok
                 && string.Equals(d.LatestAssemblyMvid, ServedBuildIdentity.OfBytes(bytes), StringComparison.Ordinal),
            "the adopted build is what the type serves");
        (served?.CompilationError).Should().BeNull();
        (served?.DeliveryHoldReason).Should().BeNull();
        Parks.IsParked(TypePath).Should().BeFalse();
    }

    // ---- the rule itself, pure ---------------------------------------------------------------------

    private static NodeTypeDefinition Stamp() => new()
    {
        Configuration = "config => config",
        CompilationStatus = CompilationStatus.Ok,
        LatestAssemblyCollection = "assemblies",
        LatestAssemblyPath = "adopted.dll",
        LastCompiledVersion = 3,
        CompiledFrameworkVersion = NodeTypeCompilationHelpers.FrameworkVersion,
        AdoptedSourceFingerprint = "bundle",
    };

    private static readonly ImmutableDictionary<string, long> OneSource =
        ImmutableDictionary<string, long>.Empty.Add("T/A/Source/x", 1);

    private static bool Covers(NodeTypeDefinition current)
    {
        var registry = new NodeTypeAdoptionRegistry();
        registry.RecordAdopted("T/A", observedVersion: 10, Stamp());
        return registry.StampNaming("T/A", current, NodeTypeCompilationHelpers.FrameworkVersion) is not null;
    }

    [Fact]
    public void AnEmptySourceSet_IsNoMeasurement_SoTheAdoptionStillCovers()
        => Covers(Stamp() with
        {
            CurrentSourceFingerprint = NodeTypeSourceFingerprint.EmptySourceSet,
            CurrentSourceVersions = ImmutableDictionary<string, long>.Empty,
        }).Should().BeTrue();

    [Fact]
    public void AMeasuredSourceSetThatDiffers_IsAMove()
        => Covers(Stamp() with { CurrentSourceFingerprint = "moved", CurrentSourceVersions = OneSource })
            .Should().BeFalse();

    [Fact]
    public void SourcesThatWereHereAndAreGone_AreAMove_NotAnArrival()
        => Covers(Stamp() with
        {
            CurrentSourceFingerprint = NodeTypeSourceFingerprint.EmptySourceSet,
            CurrentSourceVersions = ImmutableDictionary<string, long>.Empty,
            CompiledSources = OneSource,
        }).Should().BeFalse("the record was built from sources this mesh held, so their absence is a change");

    private sealed class TracksNothing : IPartitionSourceTracking
    {
        public IObservable<bool> IsTracked(string partition) => Observable.Return(false);
    }

    private sealed class LiveAdmission(Func<MeshAdmission> current) : IMeshAdmissionAuthority
    {
        public MeshAdmission Admission => current();

        public string AdmissionReason => $"test admission {current()}";
    }

    /// <summary>The compile watcher's own words on how it settled a Pending: parked, or left covered.</summary>
    private sealed class GateVerdicts : ILoggerProvider
    {
        private readonly ISubject<string> lines = Subject.Synchronize(new ReplaySubject<string>());

        public IObservable<string> For(string path) => lines
            .Where(line => line.StartsWith($"Compile watcher: {path}", StringComparison.Ordinal)
                           && (line.Contains("PARKING", StringComparison.Ordinal)
                               || line.Contains("Pending stands", StringComparison.Ordinal)))
            .Take(1);

        public ILogger CreateLogger(string categoryName) => new Recorder(lines);

        public void Dispose() { }

        private sealed class Recorder(IObserver<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => lines.OnNext(formatter(state, exception));
        }
    }
}
