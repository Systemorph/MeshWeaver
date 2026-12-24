using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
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
/// MeshWeaver#10087 / #10092 — what follows an <c>ADOPTION REFUSED … (Memex#668)</c>.
///
/// <para>The offer is a prebuilt bundle that carries NO source fingerprint, fourteen MINOR versions
/// behind the source the mesh holds. The owner refuses it and clears its coordinates. Two things
/// went wrong after that:</para>
/// <list type="number">
///   <item>the refused adoption still read as "covered by this process's adoption", so the compile
///     the refusal asks for never ran and the type stood at <c>Pending</c> with no build;</item>
///   <item>on a partition nothing syncs, every re-check of the held type wrote the same bundle and
///     refused it again, at Error each time.</item>
/// </list>
/// </summary>
public class ARefusedAdoptionDoesNotCoverTheTypeTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string SourceVersion = "4.15";
    private const string RefusedVersion = "4.1.0";

    private readonly RecordingProvider logs = new();
    private readonly LegacyBundle bundle = new();

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder).ConfigureServices(services =>
        {
            services.AddSingleton<ILoggerProvider>(logs);
            services.AddSingleton<IPartitionSourceTracking>(new TracksOnly("tracked"));
            services.AddSingleton<IPrebuiltAssemblyConsumer>(sp =>
            {
                bundle.Services = sp;
                return bundle;
            });
            return services;
        });

    private IMeshService MeshService => Mesh.ServiceProvider.GetRequiredService<IMeshService>();

    private AccessService Access => Mesh.ServiceProvider.GetRequiredService<AccessService>();

    private async Task CreateType(string partition, CancellationToken cancellationToken)
    {
        using (Access.ImpersonateAsSystem())
        {
            await MeshService.CreateNode(new MeshNode(partition)
            {
                Name = partition,
                State = MeshNodeState.Active,
                Content = JsonSerializer.SerializeToElement(new { version = SourceVersion }),
            }).Should().Within(TestTimeouts.Convergence).Emit(cancellationToken: cancellationToken);
            await MeshService.CreateNode(MeshNode.FromPath($"{partition}/Widget") with
            {
                Name = "Widget",
                NodeType = MeshNode.NodeTypePath,
                State = MeshNodeState.Active,
                Content = new NodeTypeDefinition
                {
                    Configuration = "config => config",
                    CompilationStatus = CompilationStatus.Pending,
                },
            }).Should().Within(TestTimeouts.Convergence).Emit(cancellationToken: cancellationToken);
        }
    }

    private Task<NodeTypeDefinition?> Record(string path, Func<NodeTypeDefinition, bool> state, string because)
        => Mesh.GetMeshNodeStream(path)
            .Select(n => n?.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions))
            .Should().Within(TestTimeouts.CrossSilo)
            .Match(d => d is not null && state(d), because, TestContext.Current.CancellationToken);

    private (LogLevel Level, string Text)[] Refusals(string path)
        => logs.Lines.Where(l => l.Text.StartsWith($"ADOPTION REFUSED for {path} ", StringComparison.Ordinal)).ToArray();

    [Fact(Timeout = 120_000)]
    public async Task OnATrackedPartition_TheLiveSourceIsCompiled_AfterTheRefusal()
    {
        const string path = "tracked/Widget";
        await CreateType("tracked", TestContext.Current.CancellationToken);

        var settled = await Record(path,
            d => d.CompilationStatus is CompilationStatus.Ok && d.BuildProvenance is BuildProvenance.Compiled
                 && d.RequestedSourceStampAt is null && d.CompiledSources is not null,
            "the refusal dispatches a compile of the live source, and that compile runs");

        (settled?.LatestAssemblyPath).Should().NotBeNullOrEmpty();
        Refusals(path).Count(l => l.Level >= LogLevel.Error)
            .Should().Be(1, "the premise: the bundle was adopted and then refused by its owner, said once");
    }

    [Fact(Timeout = 120_000)]
    public async Task OnAnUntrackedPartition_TheSameRefusedBundle_IsNotWrittenAgain()
    {
        const string path = "untracked/Widget";
        await CreateType("untracked", TestContext.Current.CancellationToken);
        static bool Held(NodeTypeDefinition d)
            => d is { CompilationStatus: CompilationStatus.Unavailable, BuildProvenance: BuildProvenance.AdoptionRefused };
        await Record(path, Held, "nothing may compile here, so the refused type is held");

        // A re-check of the held type, as a release request (an install, a recycle) raises it.
        var offersBefore = bundle.Offers;
        var requestedAt = DateTimeOffset.UtcNow;
        using (Access.ImpersonateAsSystem())
            await Mesh.GetMeshNodeStream(path)
                .Update<NodeTypeDefinition>(d => d with { RequestedReleaseAt = requestedAt })
                .Should().Within(TestTimeouts.Convergence).Emit(cancellationToken: TestContext.Current.CancellationToken);
        var held = await Record(path,
            d => Held(d) && d.LastReleaseRequestHandledAt >= requestedAt,
            "the request is handled and the type is held again");

        (held?.DeliveryHoldReason).Should().Contain(RefusedVersion).And.Contain(SourceVersion);
        bundle.Offers.Should().BeGreaterThan(offersBefore, "the premise: the same bundle was offered again");
        bundle.Outcomes.Count(o => o is PrebuiltAssemblySeeder.SeedOutcome.Adopted)
            .Should().Be(1, "only the first offer is written; a repeat of a refused one changes nothing");
        bundle.Outcomes.Should().Contain(PrebuiltAssemblySeeder.SeedOutcome.DeclinedAlreadyRefused,
            "and says why, apart from a source-fingerprint decline");
        Refusals(path).Count(l => l.Level >= LogLevel.Error)
            .Should().Be(1, "one hold is one Error, however often it is re-checked");
    }

    [Fact]
    public void TheOwnersRefusal_IsAnErrorWhenNew_AndInformationWhenTheRecordAlreadyCarriesIt()
    {
        var recorder = new RecordingProvider();
        var logger = recorder.CreateLogger("owner");
        var offered = Refused() with
        {
            CompilationStatus = CompilationStatus.Ok,
            LatestAssemblyCollection = "assemblies",
            LatestAssemblyPath = "adopted.dll",
            RequestedSourceStampAt = DateTimeOffset.UtcNow,
        };
        LogLevel Judge(NodeTypeDefinition record)
        {
            recorder.Lines.Clear();
            NodeTypeCompilationHelpers.ApplyAdoptedSourceStampAndReport(
                    record, new Dictionary<string, long> { ["T/A/Source/A"] = 1 }, Mesh, "T/A", logger)
                .BuildProvenance.Should().Be(BuildProvenance.AdoptionRefused);
            return recorder.Lines.Single(l => l.Text.StartsWith("ADOPTION REFUSED for T/A ", StringComparison.Ordinal)).Level;
        }

        Judge(offered).Should().Be(LogLevel.Information,
            "the record already carries this refusal, as after a restart of the process");
        var fresh = offered with { BuildProvenance = BuildProvenance.Compiled };
        Judge(fresh).Should().Be(LogLevel.Error, "a new refusal");
        Judge(fresh).Should().Be(LogLevel.Information, "the same fold run again on a contended write");
        Judge(fresh with { CurrentModuleVersion = "4.16" })
            .Should().Be(LogLevel.Error, "the source moved: a new refusal");
    }

    // ── the rules, pure ───────────────────────────────────────────────────────────────────────

    private static NodeTypeDefinition Refused() => new()
    {
        Configuration = "config => config",
        BuildProvenance = BuildProvenance.AdoptionRefused,
        AdoptedModuleVersion = RefusedVersion,
        CurrentModuleVersion = SourceVersion,
    };

    [Fact]
    public void ARefusedOrStaleVerdict_OnThisAdoption_IsNotCovered_AndAnythingElseStillIs()
    {
        var live = NodeTypeCompilationHelpers.FrameworkVersion;
        var stamp = Refused() with
        {
            BuildProvenance = BuildProvenance.Compiled,
            CompiledFrameworkVersion = live,
            LatestAssemblyCollection = "assemblies",
            LatestAssemblyPath = "adopted.dll",
            RequestedSourceStampAt = DateTimeOffset.UtcNow,
        };
        var registry = new NodeTypeAdoptionRegistry();
        registry.RecordAdopted("T/A", observedVersion: 1, stamp);

        registry.StampNaming("T/A", Refused(), live).Should().BeNull("the owner refused these bytes");
        var stale = stamp with { BuildProvenance = BuildProvenance.StaleAdopted, RequestedSourceStampAt = null };
        registry.StampNaming("T/A", stale, live)
            .Should().BeNull("the owner found them behind the source and asked for another build");
        // Controls: records that carry no verdict about THIS adoption stay covered.
        registry.StampNaming("T/A", stale with { CompiledFrameworkVersion = "old" }, live)
            .Should().NotBeNull("another generation of a roll judged its own bytes, not these");
        registry.StampNaming("T/A", stamp with { BuildProvenance = BuildProvenance.AdoptionRefused }, live)
            .Should().NotBeNull("the request still stands: the verdict is an earlier adoption's");
        registry.StampNaming("T/A", Refused() with { AdoptedModuleVersion = "4.0.0" }, live)
            .Should().NotBeNull("the verdict names another bundle");
        registry.StampNaming("T/A", new NodeTypeDefinition { Configuration = "config => config" }, live)
            .Should().NotBeNull("a clobbered record carries no verdict at all");
    }

    [Fact]
    public void AnOfferIsAlreadyRefused_OnlyWhileNothingThatDecidedItMoved()
    {
        const int bound = StaleAdoptionBound.DefaultMaxMinorVersionsBehind;
        PrebuiltAssemblySeeder.OwnerAlreadyRefused(Refused(), null, RefusedVersion, bound).Should().BeTrue();

        PrebuiltAssemblySeeder.OwnerAlreadyRefused(Refused(), null, "4.14.0", bound)
            .Should().BeFalse("another bundle");
        PrebuiltAssemblySeeder.OwnerAlreadyRefused(Refused(), "fingerprint", RefusedVersion, bound)
            .Should().BeFalse("a bundle that states a fingerprint is judged on it");
        PrebuiltAssemblySeeder.OwnerAlreadyRefused(Refused(), null, RefusedVersion, -1)
            .Should().BeFalse("the bound was lifted");
        PrebuiltAssemblySeeder.OwnerAlreadyRefused(
                Refused() with { CurrentModuleVersion = "4.2" }, null, RefusedVersion, bound)
            .Should().BeFalse("the source went back within the bound");
        PrebuiltAssemblySeeder.OwnerAlreadyRefused(
                Refused() with { BuildProvenance = BuildProvenance.Compiled }, null, RefusedVersion, bound)
            .Should().BeFalse("no refusal is on the record");
    }

    private sealed class TracksOnly(string tracked) : IPartitionSourceTracking
    {
        public IObservable<bool> IsTracked(string partition)
            => Observable.Return(string.Equals(partition, tracked, StringComparison.Ordinal));
    }

    /// <summary>Offers one old bundle with no source fingerprint, through the production seeder.</summary>
    private sealed class LegacyBundle : IPrebuiltAssemblyConsumer
    {
        private int offers;
        public IServiceProvider? Services { get; set; }
        public int Offers => Volatile.Read(ref offers);
        public ConcurrentQueue<PrebuiltAssemblySeeder.SeedOutcome> Outcomes { get; } = new();

        public IObservable<int> SeedForTypes(IReadOnlyCollection<string> typePaths) => Seed(typePaths, null);

        public IObservable<int> SeedForTypes(
            IReadOnlyCollection<string> typePaths, Action<string>? onOffered, Action<string>? onIncomplete)
            => Seed(typePaths, onOffered);

        private IObservable<int> Seed(IReadOnlyCollection<string> typePaths, Action<string>? onOffered)
        {
            Interlocked.Increment(ref offers);
            var path = typePaths.Single();
            onOffered?.Invoke(path);
            var hub = (Services ?? throw new InvalidOperationException("not wired")).GetRequiredService<IMessageHub>();
            return PrebuiltAssemblySeeder.SeedDetailed(
                    hub, path, File.ReadAllBytes(typeof(LegacyBundle).Assembly.Location), pdbBytes: null,
                    frameworkMvid: PrebuiltAssemblySeeder.LiveFrameworkMvid, logger: null,
                    dependencies: null, sourceFingerprint: null, moduleVersion: RefusedVersion)
                .Do(Outcomes.Enqueue)
                .Select(o => o is PrebuiltAssemblySeeder.SeedOutcome.Adopted ? 1 : 0);
        }
    }

    private sealed class RecordingProvider : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, string Text)> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Recorder(this);
        public void Dispose() { }

        private sealed class Recorder(RecordingProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
                => owner.Lines.Enqueue((level, formatter(state, exception)));
        }
    }
}
