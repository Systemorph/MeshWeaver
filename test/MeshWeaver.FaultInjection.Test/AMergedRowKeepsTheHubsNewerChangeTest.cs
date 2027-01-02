using System;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Testing.FaultInjection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.FaultInjection.Test;

/// <summary>
/// #9133: a hub's save was merged with a row another hub stored, and the hub made one more change before it
/// took the merged row over. The other hub is several versions ahead, so the merged row has a HIGHER version
/// than that newer change although it does not contain it.
///
/// <para>Base row 10, the other hub stored 20, this hub saves 11, which is merged and stored as 21, and holds
/// 12. Every case looks at the store AND at the hub's memory.</para>
/// </summary>
public class AMergedRowKeepsTheHubsNewerChangeTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private readonly ITestOutputHelper log = output;
    private readonly string ns = "merged" + Guid.NewGuid().ToString("N")[..8];
    private string Path => $"{ns}/Doc";

    private FaultInjectingStorageAdapter Storage => Mesh.ServiceProvider.GetRequiredService<FaultInjectingStorageAdapter>();

    /// <summary>The injector goes in BEFORE the base adds in-memory persistence.</summary>
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder.AddFaultInjectingStorage());

    /// <summary>The newer change survives, whether it touches the field of the first change or another one.</summary>
    /// <param name="sameField">The newer change is to the field the first one changed.</param>
    /// <param name="afterTheMerge">It is made once the merged row is stored; otherwise while the first save waits.</param>
    [Theory(Timeout = 120_000)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task TheNewerChange_IsInTheStoreAndInMemory(bool sameField, bool afterTheMerge)
    {
        var ct = TestContext.Current.CancellationToken;
        var hub = await MergeWhileANewerChangeIsHeld(
            n => sameField ? n with { Name = "second" } : n with { Category = "second" }, afterTheMerge, ct);

        await BothHold(hub, n => n.Description == "the other hub"
            && (sameField ? n.Name == "second" : n is { Name: "first", Category: "second" }), ct);
    }

    /// <summary>The newer change adds nothing to the row (the other hub changed that field too): the hub still
    /// takes the merged row over.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ANewerChangeThatAddsNothing_DoesNotKeepTheHubOnItsOldState()
    {
        var ct = TestContext.Current.CancellationToken;
        var hub = await MergeWhileANewerChangeIsHeld(n => n with { Description = "second" }, afterTheMerge: false, ct);

        await BothHold(hub, n => n is { Name: "first", Description: "the other hub" }, ct);
    }

    /// <summary>The newer change cannot be stored: memory is its only copy and keeps it. Once the store takes
    /// it, the hub has both.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ANewerChangeTheStoreRefuses_IsKept_AndMergedOnceTheStoreTakesIt()
    {
        var ct = TestContext.Current.CancellationToken;
        FaultSwitch? refusing = null;
        using var merged = Storage.LocalCommits.Where(c => c.Path == Path && c.Entity is MeshNode { Version: > 20 }).Take(1)
            .Subscribe(_ => refusing = Storage.RefuseWritesAsJudged(Path));
        var hub = await MergeWhileANewerChangeIsHeld(n => n with { Category = "second" }, afterTheMerge: false, ct);
        refusing.Should().NotBeNull();
        using var release = refusing!;
        await refusing!.Arrivals.Should().Within(TestTimeouts.Convergence).Emit("the save of the newer change is refused", ct);

        var held = await hub.GetWorkspace().GetMeshNodeStream().Where(n => n is not null).Take(1)
            .Should().Emit("the hub answers", ct);
        held.Category.Should().Be("second", "no stored row contains the change");

        refusing.Release();
        await BothHold(hub, n => n is { Name: "first", Category: "second", Description: "the other hub" }, ct);
    }

    private async Task<IMessageHub> MergeWhileANewerChangeIsHeld(
        Func<MeshNode, MeshNode> newer, bool afterTheMerge, CancellationToken ct)
    {
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        var stored = new MeshNode("Doc", ns)
        {
            Name = "base", NodeType = "Markdown", State = MeshNodeState.Active, Version = 10,
            CreatedDate = DateTimeOffset.UtcNow, LastModified = DateTimeOffset.UtcNow,
        };
        await Storage.Inner.Write(stored, Mesh.JsonSerializerOptions).Should().Emit("the node is stored", ct);
        await access.RunAsSystem(() => Mesh.NodeOperationIssuingHub()
                .Observe(new PingRequest(), o => o.WithTarget(new Address(Path))))
            .Should().Within(TestTimeouts.Convergence).Emit("the node's hub answers", ct);
        var hub = Mesh.GetHostedHub(new Address(Path), HostedHubCreation.Never)!;
        IObservable<MeshNode> Change(Func<MeshNode, MeshNode> change)
            => access.RunAsSystem(() => hub.GetWorkspace().GetMeshNodeStream().Update(change));

        using var hold = Storage.HoldWrites(Path);
        await Change(n => n with { Name = "first" }).Should().Emit("the first change is confirmed", ct);
        (await Storage.HeldWrites(Path).Should().Within(TestTimeouts.Convergence).Emit("its save is with the store", ct))
            .Version.Should().Be(11);
        await Storage.Inner.Write(stored with
            {
                Description = "the other hub", Version = 20, LastModified = DateTimeOffset.UtcNow,
            }, Mesh.JsonSerializerOptions).Should().Emit("the other hub's save is stored", ct);

        var second = (afterTheMerge
                // Inside the commit of the merged row, so before the save is answered and the row taken over.
                ? Storage.LocalCommits.Where(c => c.Path == Path && c.Entity is MeshNode { Version: > 20 }).Take(1)
                    .SelectMany(_ => Change(newer))
                : Change(newer))
            .Replay();
        using var connected = second.Connect();
        if (!afterTheMerge)
            await second.Should().Emit("the newer change is confirmed", ct);
        hold.Release();
        var confirmed = await second.Should().Within(TestTimeouts.Convergence).Emit("the newer change is confirmed", ct);
        confirmed.Version.Should().Be(12, "it was made before the hub took the merged row over");
        return hub;
    }

    private async Task BothHold(IMessageHub hub, Func<MeshNode, bool> expected, CancellationToken ct)
    {
        var memory = hub.GetWorkspace().GetMeshNodeStream().Where(n => n is not null);
        var last = await Observable.Interval(TimeSpan.FromMilliseconds(100)).StartWith(0L)
            .SelectMany(_ => Storage.Inner.Read(Path, Mesh.JsonSerializerOptions).Take(1))
            .CombineLatest(memory, (row, held) => (Row: row!, Held: held))
            .TakeUntil(Observable.Timer(TimeSpan.FromSeconds(20)))
            .TakeUntil(x => expected(x.Row) && expected(x.Held) && x.Row.Version == x.Held.Version)
            .LastAsync().Should().Within(TestTimeouts.CrossSilo).Emit("store and memory are read", ct);
        string Show(MeshNode n) => $"v{n.Version} name={n.Name} category={n.Category} description={n.Description}";
        log.WriteLine($"store:  {Show(last.Row)}");
        log.WriteLine($"memory: {Show(last.Held)}");
        expected(last.Row).Should().BeTrue($"the store holds both hubs' changes: {Show(last.Row)}");
        expected(last.Held).Should().BeTrue($"the hub's memory holds both hubs' changes: {Show(last.Held)}");
        last.Held.Version.Should().Be(last.Row.Version, "the hub took the stored row over");
    }
}
