using System;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Compiler.Pipeline.Test;

/// <summary>
/// 🚨 <b>A <c>Pending</c> is as old as its DISPATCH, not as old as the type's last release</b>
/// (MeshWeaver#9425).
///
/// <para>The one Pending door recorded no time, so the age of a <c>Pending</c> was read from the last
/// handled release request or the last compile start. Only the release watcher moves either mark on
/// dispatch; the adoption stamp, the sources watcher and the kickoffs do not. A type last released
/// weeks ago whose adoption stamp dispatched a compile just now therefore read as "Pending for weeks",
/// and the release request an install raises moments later settled that LIVE dispatch as abandoned.
/// The reported age was the time since the type's previous release.</para>
/// </summary>
public class APendingIsAsOldAsItsDispatchTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private readonly string TypePath = "type/Dispatched" + Guid.NewGuid().ToString("N")[..8];

    private IMeshService MeshService => Mesh.ServiceProvider.GetRequiredService<IMeshService>();

    private static readonly TimeSpan Weeks = TimeSpan.FromDays(54);

    /// <summary>A type settled at Ok whose last release and compile are weeks old.</summary>
    private static NodeTypeDefinition ReleasedWeeksAgo(DateTimeOffset now) => new()
    {
        CompilationStatus = CompilationStatus.Ok,
        LastCompileStartedAt = now - Weeks - TimeSpan.FromDays(30),
        LastReleaseRequestHandledAt = now - Weeks,
        RequestedReleaseAt = now - Weeks,
    };

    [Fact]
    public void AFreshDispatchOfATypeReleasedWeeksAgo_IsNotStale()
    {
        var now = DateTimeOffset.UtcNow;
        var pending = NodeTypeCompilationHelpers.DispatchPending(ReleasedWeeksAgo(now), modulesHash: null);

        NodeTypeCompilationHelpers.InFlightCompileIsStale(pending, now.AddSeconds(5))
            .Should().BeNull("this Pending began seconds ago; the weeks-old marks belong to the previous release");
        AbandonedInFlightWatchdog.StaleSince(pending, now.AddSeconds(5)).Should().BeNull();
    }

    [Fact]
    public void ADispatchStandingPastTheFloor_IsStaleSinceItsDispatch()
    {
        var now = DateTimeOffset.UtcNow;
        var pending = NodeTypeCompilationHelpers.DispatchPending(ReleasedWeeksAgo(now), modulesHash: null);
        var later = now + NodeTypeCompilationHelpers.InFlightStaleAfter + TimeSpan.FromMinutes(1);

        NodeTypeCompilationHelpers.InFlightCompileIsStale(pending, later)
            .Should().Be(pending.LastCompileDispatchedAt, "the reported age is the age of this Pending");
        // A request absorbed by the standing Pending moves the handled mark, never the Pending's age.
        NodeTypeCompilationHelpers.InFlightCompileIsStale(
                pending with { LastReleaseRequestHandledAt = later.AddSeconds(-1) }, later)
            .Should().Be(pending.LastCompileDispatchedAt, "an absorbed request does not make a wedge younger");
    }

    [Fact]
    public void ReDispatchingAStandingPending_KeepsItsAge_AndANewOneStartsAfresh()
    {
        var weeksAgo = DateTimeOffset.UtcNow - Weeks;
        var standing = ReleasedWeeksAgo(DateTimeOffset.UtcNow) with
        {
            CompilationStatus = CompilationStatus.Pending,
            LastCompileDispatchedAt = weeksAgo,
        };
        NodeTypeCompilationHelpers.DispatchPending(standing, modulesHash: null).LastCompileDispatchedAt
            .Should().Be(weeksAgo, "the lock has been held since then, whoever asks again");
        NodeTypeCompilationHelpers.DispatchPending(
                standing with { CompilationStatus = CompilationStatus.Ok }, modulesHash: null).LastCompileDispatchedAt
            .Should().NotBe(weeksAgo, "a dispatch from a settled status is a new Pending");
    }

    /// <summary>A record written before the dispatch time existed: its age is still read from the old marks,
    /// so a Pending that really stands since weeks is found.</summary>
    [Fact]
    public void ALegacyPendingWithoutADispatchTime_StandingForWeeks_IsStale()
    {
        var now = DateTimeOffset.UtcNow;
        var legacy = ReleasedWeeksAgo(now) with { CompilationStatus = CompilationStatus.Pending };
        AbandonedInFlightWatchdog.StaleSince(legacy, now).Should().Be(now - Weeks);
        AbandonedInFlightWatchdog.StaleSince(
                NodeTypeCompilationHelpers.DispatchPending(legacy, modulesHash: null), now)
            .Should().Be(now - Weeks, "asking again does not hide a wedge of unknown dispatch time");
    }

    /// <summary>
    /// The production sequence on a real hub: a module type last released weeks ago is dispatched
    /// <c>Pending</c> and waits for the bundle pass, and the install's release request arrives seconds
    /// later. The dispatch is alive, so the request waits for it. Control: the same record whose Pending
    /// really was dispatched weeks ago is settled by the same request.
    /// </summary>
    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARequestClearsAPendingOnlyWhenThatPendingIsOld(bool pendingSinceWeeks)
    {
        var ct = TestContext.Current.CancellationToken;
        var now = DateTimeOffset.UtcNow;
        using var hold = Mesh.ServiceProvider.GetRequiredService<NodeTypeAdoptionRegistry>().HoldBootSeeding();
        await MeshService.CreateNode(MeshNode.FromPath(TypePath) with
            {
                Name = "Dispatched",
                NodeType = MeshNode.NodeTypePath,
                State = MeshNodeState.Active,
                Content = ReleasedWeeksAgo(now) with
                {
                    Configuration = "config => config",
                    LatestAssemblyMvid = "0000cccc0000cccc",
                    CompiledFrameworkVersion = NodeTypeCompilationHelpers.FrameworkVersion,
                    AdoptedSourceFingerprint = "bundlefingerprint0000000",
                    BuildProvenance = BuildProvenance.AdoptedVerified,
                },
            })
            .Should().Within(60.Seconds()).Emit(cancellationToken: ct);

        await Mesh.GetMeshNodeStream(TypePath)
            .Update<NodeTypeDefinition>(d =>
            {
                var pending = NodeTypeCompilationHelpers.DispatchPending(d, Mesh);
                return pendingSinceWeeks ? pending with { LastCompileDispatchedAt = now - Weeks } : pending;
            })
            .Should().Within(60.Seconds()).Emit(cancellationToken: ct);
        await Mesh.GetMeshNodeStream(TypePath)
            .Update<NodeTypeDefinition>(d => d with
            {
                RequestedReleaseAt = DateTimeOffset.UtcNow,
                RequestedReleaseBy = "install",
            })
            .Should().Within(60.Seconds()).Emit(cancellationToken: ct);

        var answered = Mesh.GetMeshNodeStream(TypePath)
            .Where(n => n.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions)
                is { } d && d.LastReleaseRequestHandledAt > now);
        if (pendingSinceWeeks)
            await answered.Should().Within(60.Seconds())
                .Emit("a Pending nobody has taken up for weeks is settled and dispatched again", ct);
        else
            await answered.Should().NotEmit(5.Seconds(),
                "the Pending was dispatched seconds ago and is waiting for the bundle pass; nothing was abandoned",
                cancellationToken: ct);
    }

    /// <summary>A record that has stood at <c>Pending</c> for weeks with nobody to compile it comes back
    /// to <c>Ok</c> by itself once its hub is active; no request is raised here.</summary>
    [Fact(Timeout = 180_000)]
    public async Task ARecordPendingSinceWeeks_HealsWhenItsHubActivates()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = DateTimeOffset.UtcNow;
        await CreateType(ct, new NodeTypeDefinition
        {
            CompilationStatus = CompilationStatus.Pending,
            LastCompileStartedAt = now - Weeks,
            LastReleaseRequestHandledAt = now - Weeks,
            RequestedReleaseAt = now - Weeks,
        });
        var healed = await Settled(d => d.LatestAssemblyPath is not null && d.LastCompileStartedAt > now,
            "activation takes up a Pending nobody owns");
        healed.CompilationStatus.Should().Be(CompilationStatus.Ok);
    }

    private async Task CreateType(CancellationToken ct, NodeTypeDefinition state) =>
        await MeshService.CreateNode(new MeshNode("api", $"{TypePath}/Source")
            {
                NodeType = "Code",
                Name = "api",
                State = MeshNodeState.Active,
                Content = new CodeConfiguration
                {
                    Language = "csharp",
                    Code = "public record DispatchedContent { public string Title { get; init; } = \"\"; }",
                },
            })
            .SelectMany(_ => MeshService.CreateNode(MeshNode.FromPath(TypePath) with
            {
                Name = TypePath[(TypePath.LastIndexOf('/') + 1)..],
                NodeType = MeshNode.NodeTypePath,
                State = MeshNodeState.Active,
                Content = state with { Configuration = "config => config.WithContentType<DispatchedContent>()" },
            }))
            .Should().Within(60.Seconds()).Emit(cancellationToken: ct);

    private async Task<NodeTypeDefinition> Settled(Func<NodeTypeDefinition, bool> predicate, string because)
    {
        var node = await Mesh.GetMeshNodeStream(TypePath)
            .Should().Within(90.Seconds())
            .Match(n => n.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions)
                    is { CompilationStatus: CompilationStatus.Ok } d && predicate(d),
                because, TestContext.Current.CancellationToken);
        return node.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions)
            ?? throw new InvalidOperationException("the matched node carries a NodeTypeDefinition");
    }
}
