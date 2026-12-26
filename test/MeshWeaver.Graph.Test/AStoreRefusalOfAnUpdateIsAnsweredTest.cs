using System;
using System.Diagnostics;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Markdown;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Testing.FaultInjection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// #10282 — the store REFUSES an update for good (a content it cannot hold, such as a NUL character in a
/// PostgreSQL document; no retry cures that). The requester of the cross-hub
/// <c>CreateOrUpdateNode</c> must hear the store's own words, not run into its deadline.
/// </summary>
public class AStoreRefusalOfAnUpdateIsAnsweredTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder).AddFaultInjectingStorageOverTheChain();

    private FaultInjectingStorageAdapter Store => Mesh.ServiceProvider.GetRequiredService<FaultInjectingStorageAdapter>();

    private static MeshNode Page(string id, string text) => new(id, TestPartition)
    {
        Name = id,
        NodeType = "Markdown",
        State = MeshNodeState.Active,
        Content = new MarkdownContent { Content = text },
    };

    private Task<Notification<MeshNode>> Upsert(MeshNode node, CancellationToken ct) =>
        Mesh.ServiceProvider.GetRequiredService<AccessService>()
            .RunAsSystem(() => NodeFactory.CreateOrUpdateNode(node))
            .Take(1).Materialize().Take(1)
            .Should().Within(TestTimeouts.Convergence).Emit("the writer is answered", ct);

    /// <summary>
    /// Several passes of one writer, as in the report: every pass is answered with the refusal, also when
    /// it sends the same content again and the owner's memory is already ahead of the store.
    /// </summary>
    /// <param name="sameContent">Whether each pass sends the same content or a new one.</param>
    [Theory(Timeout = 240_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EveryPassHearsTheRefusal(bool sameContent)
    {
        var ct = TestContext.Current.CancellationToken;
        var id = "refused" + Guid.NewGuid().ToString("N")[..8];
        var path = $"{TestPartition}/{id}";
        (await Upsert(Page(id, "v1"), ct)).Kind.Should().Be(NotificationKind.OnNext, "CONTROL: the store takes the first write");

        using (var refused = Store.RefuseWritesAsJudged(path))
        {
            for (var pass = 1; pass <= 4; pass++)
            {
                var clock = Stopwatch.StartNew();
                var answer = await Upsert(Page(id, sameContent ? "v2" : $"v{pass + 1}"), ct);
                Output.WriteLine($"pass {pass}: {clock.ElapsedMilliseconds} ms, {answer.Kind}, {answer.Exception?.GetType().Name}: {answer.Exception?.Message}");
                refused.ArrivalCount.Should().BeGreaterThan(0, "CONTROL: the store refused a write");
                answer.Kind.Should().Be(NotificationKind.OnError, $"pass {pass}: the store holds nothing of this write");
                answer.Exception!.Message.Should().Contain("the store refused the write", $"pass {pass}: the cause reaches the writer");
            }
            (await Store.Inner.Read(path, Mesh.JsonSerializerOptions).Should().Within(TestTimeouts.Convergence).Emit("the row", ct))!
                .ContentAs<MarkdownContent>(Mesh.JsonSerializerOptions)!.Content.Should().Be("v1", "CONTROL: nothing was stored");
        }

        (await Upsert(Page(id, "good"), ct)).Kind.Should().Be(NotificationKind.OnNext, "a content the store takes is written again");
        (await Store.Inner.Read(path, Mesh.JsonSerializerOptions).Should().Within(TestTimeouts.Convergence).Emit("the row", ct))!
            .ContentAs<MarkdownContent>(Mesh.JsonSerializerOptions)!.Content.Should().Be("good");
    }

    /// <summary>
    /// The writer repeats the SAME update after the refusal. The owner's memory already holds it, so there
    /// is nothing to change any more; but the store never took it, and a success would be a lie.
    /// </summary>
    [Fact(Timeout = 240_000)]
    public async Task ARepeatedUpdateIsNotCalledASuccess_WhileTheStoreHoldsNothingOfIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var id = "repeated" + Guid.NewGuid().ToString("N")[..8];
        var path = $"{TestPartition}/{id}";
        (await Upsert(Page(id, "v1"), ct)).Kind.Should().Be(NotificationKind.OnNext, "CONTROL: the store takes the first write");

        Task<Notification<MeshNode>> Rename() => Mesh.ServiceProvider.GetRequiredService<AccessService>()
            .RunAsSystem(() => Mesh.GetWorkspace().GetMeshNodeStream(path).Update(n => n with { Name = "renamed" }))
            .Take(1).Materialize().Take(1)
            .Should().Within(TestTimeouts.Convergence).Emit("the writer is answered", ct);

        using (Store.RefuseWritesAsJudged(path))
            for (var pass = 1; pass <= 3; pass++)
            {
                var answer = await Rename();
                Output.WriteLine($"pass {pass}: {answer.Kind} {answer.Exception?.Message}");
                answer.Kind.Should().Be(NotificationKind.OnError, $"pass {pass}: the store holds nothing of this write");
                answer.Exception!.Message.Should().Contain("the store refused the write", $"pass {pass}: the cause reaches the writer");
            }

        (await Rename()).Kind.Should().Be(NotificationKind.OnNext, "the store takes writes again");
        (await Store.Inner.Read(path, Mesh.JsonSerializerOptions).Should().Within(TestTimeouts.Convergence).Emit("the row", ct))!
            .Name.Should().Be("renamed", "a success means the store holds the write");
    }

    /// <summary>The same question put to the OWNER: a patch that asks for what its memory already holds.</summary>
    [Fact(Timeout = 240_000)]
    public async Task TheOwnerAnswersAPatchItAlreadyHolds_WithTheRefusalOfTheStore()
    {
        var ct = TestContext.Current.CancellationToken;
        var id = "held" + Guid.NewGuid().ToString("N")[..8];
        var path = $"{TestPartition}/{id}";
        (await Upsert(Page(id, "v1"), ct)).Kind.Should().Be(NotificationKind.OnNext, "CONTROL: the store takes the first write");

        async Task<PatchDataResponse> Patch() => (await Mesh.ServiceProvider.GetRequiredService<AccessService>()
            .RunAsSystem(() => GetClient().Observe<PatchDataResponse>(
                new PatchDataRequest(new MeshNodeReference(), new RawJson("{\"name\":\"renamed\"}")),
                o => o.WithTarget(new Address(path))))
            .Should().Within(TestTimeouts.Convergence).Emit("the owner answers", ct)).Message;

        using (Store.RefuseWritesAsJudged(path))
            for (var pass = 1; pass <= 3; pass++)
            {
                var answer = await Patch();
                Output.WriteLine($"pass {pass}: {answer.Success} {answer.Error}");
                answer.Success.Should().BeFalse($"pass {pass}: the store holds nothing of this write");
                answer.Error.Should().Contain("the store refused the write", $"pass {pass}: the cause reaches the writer");
            }

        (await Patch()).Success.Should().BeTrue("the store takes writes again");
        (await Store.Inner.Read(path, Mesh.JsonSerializerOptions).Should().Within(TestTimeouts.Convergence).Emit("the row", ct))!
            .Name.Should().Be("renamed", "a success means the store holds the write");
    }
}
