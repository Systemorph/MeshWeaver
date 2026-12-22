using System;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Security;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// A guarded transition is ONE decision (MeshWeaver#9586). Two writers act on the same pending node:
/// the owner's own hub revokes it while a client accepts it, and the acceptance changes two fields.
/// <c>Update</c> keeps the field that did not conflict, so the node ends revoked AND confirmed.
/// <c>UpdateAtomic</c> must leave nothing of the refused acceptance behind: the lambda runs again on
/// the revoked node and its guard declines.
/// </summary>
public class AtomicUpdateTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Pending = "pending";
    private const string Accepted = "accepted";
    private const string Revoked = "revoked";

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
    {
        builder.ConfigureServices(services => services
            .AddSingleton<IStaticNodeProvider, StampedProbeTypeProvider>());
        return base.ConfigureMesh(builder);
    }

    private StampedProbeContent ContentOf(MeshNode node) =>
        node.ContentAs<StampedProbeContent>(Mesh.JsonSerializerOptions)!;

    /// <summary>
    /// The plain update is the control: it shows that the race was really staged and that the partial
    /// commit is what the atomic form prevents.
    /// </summary>
    [Theory(Timeout = 120000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARefusedTransition_LeavesNothingBehind_OnlyWhenItIsAtomic(bool atomic)
    {
        var ct = TestContext.Current.CancellationToken;
        var id = "au" + Guid.NewGuid().ToString("N")[..8];
        var path = $"{TestPartition}/{id}";
        await Mesh.ServiceProvider.GetRequiredService<IMeshService>()
            .CreateNode(new MeshNode(id, TestPartition)
            {
                Name = id,
                NodeType = StampedProbeTypeProvider.NotDeclaring,
                State = MeshNodeState.Active,
                Content = new StampedProbeContent { Title = Pending },
            }).Take(1)
            .Should().Within(60.Seconds()).Emit("the node must exist first", cancellationToken: ct);

        var stream = Mesh.GetWorkspace().GetMeshNodeStream(path);
        using var keepAlive = stream.Subscribe(_ => { }, ex => Output.WriteLine($"keep-alive faulted: {ex}"));
        await stream.Where(n => n is not null).Should().Within(60.Seconds())
            .Emit("the client reads the pending node", cancellationToken: ct);
        var owner = Mesh.GetHostedHub(new Address(path), HostedHubCreation.Never);
        owner.Should().NotBeNull("the read activated the node's hub");

        // Held as a field, not awaited: the client's transition below waits for it INSIDE its lambda,
        // so the client has decided on the pending node before the owner's revocation can reach it.
        var ownStream = owner!.GetWorkspace().GetMeshNodeStream();
        var revoked = 0;
        using var watch = ownStream
            .Where(n => n is not null && ContentOf(n).Title == Revoked)
            .Subscribe(_ => Volatile.Write(ref revoked, 1), ex => Output.WriteLine($"owner watch faulted: {ex}"));

        var runs = 0;
        var staged = true;
        StampedProbeContent Accept(StampedProbeContent content)
        {
            if (Interlocked.Increment(ref runs) == 1)
            {
                using var write = ownStream
                    .Update(n => n with { Content = ContentOf(n) with { Title = Revoked } })
                    .Subscribe(_ => { }, ex => Output.WriteLine($"revoke faulted: {ex}"));
                staged = SpinWait.SpinUntil(() => Volatile.Read(ref revoked) == 1, 20.Seconds());
            }
            return content.Title == Pending
                ? content with { Title = Accepted, ConfirmedBy = "client" }
                : content;
        }

        await (atomic
                ? stream.UpdateAtomic<StampedProbeContent>(Accept)
                : stream.Update<StampedProbeContent>(Accept))
            .Take(1)
            .Should().Within(60.Seconds()).Emit("the write settles: the second run declines", cancellationToken: ct);

        staged.Should().BeTrue("the owner committed the revocation before the client's patch was sent");
        runs.Should().BeGreaterThan(1, "the owner refused the first attempt, so the lambda decided again");
        var final = await ownStream
            .Where(n => n is not null && ContentOf(n).Title == Revoked)
            .Should().Within(60.Seconds()).Emit("the node stays revoked", cancellationToken: ct);
        ContentOf(final).ConfirmedBy.Should().Be(atomic ? null : "client",
            atomic
                ? "nothing of the refused acceptance may be committed"
                : "the plain update keeps the field that did not conflict");
    }
}
