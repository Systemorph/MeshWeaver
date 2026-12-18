using System;
using System.Reactive.Linq;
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
/// 🚨 <b>An abandoned in-flight compile status is settled and re-dispatched with NO release request</b>
/// (MeshWeaver#9425). #8568 settles a <c>Pending</c>/<c>Compiling</c> that no live compile owns, but only
/// when a request arrives; measured in production, types sat abandoned for days (the oldest 30) until an
/// unrelated merge raised one. Here nobody raises a request: the type must still come back to <c>Ok</c>
/// with a fresh compile. Controls: a RECENT in-flight compile and a long compile whose activity is alive
/// are left alone. Negative control: without <see cref="AbandonedInFlightWatchdog"/> installed the
/// abandoned scenario stays <c>Compiling</c> and times out.
/// </summary>
public class AnAbandonedInFlightCompileIsRedispatchedWithoutARequestTest(ITestOutputHelper output)
    : MonolithMeshTestBase(output)
{
    private readonly string TypePath = "type/Abandoned" + Guid.NewGuid().ToString("N")[..8];

    private IMeshService MeshService => Mesh.ServiceProvider.GetRequiredService<IMeshService>();

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .ConfigureServices(s => s.AddSingleton(new AbandonedInFlightWatchdogOptions(TimeSpan.FromSeconds(1))));

    [Fact]
    public void OnlyAnInFlightStatusPastTheFloorIsEligible()
    {
        var now = DateTimeOffset.UtcNow;
        var old = now - NodeTypeCompilationHelpers.InFlightStaleAfter - TimeSpan.FromMinutes(1);
        AbandonedInFlightWatchdog.StaleSince(
                new NodeTypeDefinition { CompilationStatus = CompilationStatus.Pending, LastReleaseRequestHandledAt = old }, now)
            .Should().Be(old, "a Pending nobody dispatched for longer than the floor is abandoned-eligible");
        AbandonedInFlightWatchdog.StaleSince(
                new NodeTypeDefinition { CompilationStatus = CompilationStatus.Compiling, LastCompileStartedAt = old }, now)
            .Should().Be(old);
        AbandonedInFlightWatchdog.StaleSince(
                new NodeTypeDefinition { CompilationStatus = CompilationStatus.Compiling, LastCompileStartedAt = now.AddSeconds(-30) }, now)
            .Should().BeNull("a recent compile is genuinely in flight");
        AbandonedInFlightWatchdog.StaleSince(
                new NodeTypeDefinition { CompilationStatus = CompilationStatus.Ok, LastCompileStartedAt = old }, now)
            .Should().BeNull("a settled status is never touched");
        AbandonedInFlightWatchdog.StaleSince(
                new NodeTypeDefinition { CompilationStatus = CompilationStatus.Unavailable, LastCompileStartedAt = old }, now)
            .Should().BeNull("a settled status is never touched");
    }

    [Fact(Timeout = 180_000)]
    public async Task AnAbandonedCompilingStatus_IsRedispatchedWithoutARequest()
    {
        var ct = TestContext.Current.CancellationToken;
        await CreateTypeAndSettle();

        var hourAgo = DateTimeOffset.UtcNow.AddHours(-1);
        // No activity path, an hour-old start: no live compile owns it. Nobody raises a request.
        await Mesh.GetMeshNodeStream(TypePath)
            .Update<NodeTypeDefinition>(d => d with
            {
                CompilationStatus = CompilationStatus.Compiling,
                LastCompileStartedAt = hourAgo,
                LastReleaseRequestHandledAt = hourAgo,
                RequestedReleaseAt = hourAgo,
                LastCompilationActivityPath = null,
            })
            .Should().Within(60.Seconds()).Emit(cancellationToken: ct);
        // Anything that happened before this instant (a late write of the creation's own compile) cannot
        // satisfy the assertion: only a compile STARTED and a request HANDLED after the wedge counts.
        var wedgedAt = DateTimeOffset.UtcNow;

        var node = await Mesh.GetMeshNodeStream(TypePath)
            .Should().Within(90.Seconds())
            .Match(n => n.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions)
                    is { CompilationStatus: CompilationStatus.Ok } d
                    && d.LastCompileStartedAt > wedgedAt
                    && d.LastReleaseRequestHandledAt > wedgedAt,
                "an abandoned in-flight status must be settled and re-dispatched with no release request", ct);
        node.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions)?.LatestAssemblyPath
            .Should().NotBeNull("the re-dispatched compile published a build");
    }

    [Fact(Timeout = 120_000)]
    public async Task ARecentInFlightCompile_IsLeftAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        var settled = await CreateTypeAndSettle();

        await Mesh.GetMeshNodeStream(TypePath)
            .Update<NodeTypeDefinition>(d => d with
            {
                CompilationStatus = CompilationStatus.Compiling,
                LastCompileStartedAt = DateTimeOffset.UtcNow,
            })
            .Should().Within(60.Seconds()).Emit(cancellationToken: ct);

        await Mesh.GetMeshNodeStream(TypePath)
            .Where(n => n.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions) is { } d
                && d.RequestedReleaseAt > settled.RequestedReleaseAt)
            .Should().NotEmit(5.Seconds(), "a compile younger than the floor owns the single-flight lock — no request is raised for it",
                cancellationToken: ct);
    }

    [Fact(Timeout = 120_000)]
    public async Task ALongCompileWithALiveOwner_IsLeftAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        var settled = await CreateTypeAndSettle();

        var activityId = "live" + Guid.NewGuid().ToString("N")[..8];
        var activityPath = $"{TypePath}/_Activity/{activityId}";
        await MeshService.CreateNode(new MeshNode(activityId, $"{TypePath}/_Activity")
            {
                Name = "Compile (live owner)",
                NodeType = GraphNodeTypeNames.Activity,
                MainNode = TypePath,
                State = MeshNodeState.Active,
                Content = new MeshWeaver.Data.ActivityLog(MeshWeaver.Data.ActivityCategory.Compilation)
                {
                    Id = activityId,
                    HubPath = TypePath,
                    Status = MeshWeaver.Data.ActivityStatus.Running,
                },
            })
            .Should().Within(60.Seconds()).Emit(cancellationToken: ct);

        var hourAgo = DateTimeOffset.UtcNow.AddHours(-1);
        await Mesh.GetMeshNodeStream(TypePath)
            .Update<NodeTypeDefinition>(d => d with
            {
                CompilationStatus = CompilationStatus.Compiling,
                LastCompileStartedAt = hourAgo,
                LastReleaseRequestHandledAt = hourAgo,
                LastCompilationActivityPath = activityPath,
            })
            .Should().Within(60.Seconds()).Emit(cancellationToken: ct);

        await Mesh.GetMeshNodeStream(TypePath)
            .Where(n => n.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions) is { } d
                && d.RequestedReleaseAt > settled.RequestedReleaseAt)
            .Should().NotEmit(6.Seconds(), "a compile whose activity is alive owns the lock however long it has run — no request is raised for it",
                cancellationToken: ct);
    }

    private async Task<NodeTypeDefinition> CreateTypeAndSettle()
    {
        var ct = TestContext.Current.CancellationToken;
        await MeshService.CreateNode(MeshNode.FromPath(TypePath) with
            {
                Name = TypePath[(TypePath.LastIndexOf('/') + 1)..],
                NodeType = MeshNode.NodeTypePath,
                State = MeshNodeState.Active,
                Content = new NodeTypeDefinition
                {
                    Configuration = "config => config.WithContentType<AbandonedContent>()",
                },
            })
            .SelectMany(_ => MeshService.CreateNode(new MeshNode("api", $"{TypePath}/Source")
            {
                NodeType = "Code",
                Name = "api",
                State = MeshNodeState.Active,
                Content = new CodeConfiguration
                {
                    Language = "csharp",
                    Code = "public record AbandonedContent { public string Title { get; init; } = \"\"; }",
                },
            }))
            .Should().Within(60.Seconds()).Emit(cancellationToken: ct);
        var requestedAt = DateTimeOffset.UtcNow;
        await Mesh.GetMeshNodeStream(TypePath)
            .Update<NodeTypeDefinition>(d => d with { RequestedReleaseAt = requestedAt, RequestedReleaseBy = "test" })
            .Should().Within(60.Seconds()).Emit(cancellationToken: ct);
        var node = await Mesh.GetMeshNodeStream(TypePath)
            .Should().Within(90.Seconds())
            .Match(n => n.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions)
                    is { CompilationStatus: CompilationStatus.Ok } d
                    && d.LatestAssemblyPath is not null
                    && d.LastReleaseRequestHandledAt >= requestedAt,
                "the creation's own release request must be handled before the scenario starts", ct);
        var settled = node.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions)
            ?? throw new InvalidOperationException("the matched node carries a NodeTypeDefinition");
        // The first compile's activity must have FINISHED, or it is a live owner of the wedge below.
        if (settled.LastCompilationActivityPath is { } firstActivity)
            await Mesh.GetMeshNodeStream(firstActivity).Should().Within(60.Seconds())
                .Match(n => n.ContentAs<MeshWeaver.Data.ActivityLog>(Mesh.JsonSerializerOptions)
                        is { Status: not MeshWeaver.Data.ActivityStatus.Running },
                    "the first compile's activity has finished", ct);
        return settled;
    }
}
