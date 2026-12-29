using System;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Connection.Orleans;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Orleans;
using MeshWeaver.Hosting.Orleans.Test;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Hosting;
using Xunit;

namespace MeshWeaver.FaultInjection.Test;

/// <summary>What the #10443 cases share: a node owned on silo 0, held by silo 1's node cache.</summary>
internal static class GoneProcessCase
{
    /// <summary>The silo that owns the node and routes the pushes.</summary>
    internal const int Owner = 0;

    /// <summary>The silo whose cache hub holds the node's stream.</summary>
    internal const int Holder = 1;

    /// <summary>The address of the holder's node cache: the subscriber the owner pushes to.</summary>
    internal static Address Subscriber(FaultInjectionCluster mesh) => new("cache", mesh.Hub(Holder).Address.Id);

    /// <summary>The workspace of the node's owner on silo 0.</summary>
    internal static Workspace OwnerWorkspace(FaultInjectionCluster mesh, HeldRead held)
    {
        var hub = mesh.Hub(Owner).GetHostedHub(new Address(held.Path), HostedHubCreation.Never);
        hub.Should().NotBeNull("the node's owner is activated on the owner silo");
        return hub!.GetWorkspace().Should().BeOfType<Workspace>().Subject;
    }

    /// <summary>Writes the node on its owner's silo once a second.</summary>
    internal static IDisposable KeepWriting(FaultInjectionCluster mesh, HeldRead held) =>
        Observable.Interval(TimeSpan.FromSeconds(1))
            .Select(i => held.WriteFrom(mesh, Owner, $"w{i}").Take(1)
                .Catch<MeshNode, Exception>(_ => Observable.Empty<MeshNode>()))
            .Concat()
            .Subscribe();

    /// <summary>The holder's routing service.</summary>
    internal static OrleansRoutingService HolderRouting(FaultInjectionCluster mesh) =>
        mesh.Hub(Holder).ServiceProvider.GetRequiredService<IRoutingService>()
            .Should().BeOfType<OrleansRoutingService>().Subject;

    /// <summary>
    /// Loses the LIVE holder's directory entry: every push from the owner's silo is refused, exactly as a
    /// throw-away activation refuses it, until the holder attaches its address again. The holder's own
    /// attach is held until the returned entry is released.
    /// </summary>
    internal static LostDirectoryEntry LoseTheHoldersEntry(FaultInjectionCluster mesh) =>
        LoseTheEntryOf(mesh, Subscriber(mesh).ToString());

    /// <summary>The same for any address the holder's silo hosts.</summary>
    internal static LostDirectoryEntry LoseTheEntryOf(FaultInjectionCluster mesh, string address)
    {
        var entry = new LostDirectoryEntry(address);
        mesh.Silo(Owner).GetRequiredService<LostEntrySlot>().Entry = entry;
        mesh.Silo(Holder).GetRequiredService<LostEntrySlot>().Entry = entry;
        return entry;
    }
}

/// <summary>One lost directory entry, shared by the two silos of a case.</summary>
internal sealed class LostDirectoryEntry(string address)
{
    private readonly AsyncSubject<System.Reactive.Unit> released = new();
    private int refused;
    private int restored;

    /// <summary>The address whose entry is lost.</summary>
    public string Address => address;

    /// <summary>How many deliveries were refused for the lack of it.</summary>
    public int Refused => Volatile.Read(ref refused);

    /// <summary>Whether the owner of the address has attached it again.</summary>
    public bool IsRestored => Volatile.Read(ref restored) == 1;

    /// <summary>Completes when the owner may attach.</summary>
    public IObservable<System.Reactive.Unit> Released => released;

    /// <summary>Lets the owner's attach through. It still has to make one.</summary>
    public void Release()
    {
        released.OnNext(System.Reactive.Unit.Default);
        released.OnCompleted();
    }

    internal void CountRefusal() => Interlocked.Increment(ref refused);

    internal void Restore() => Volatile.Write(ref restored, 1);
}

/// <summary>The lost entry of one silo, if any. A DI singleton per silo, never static.</summary>
internal sealed class LostEntrySlot
{
    private LostDirectoryEntry? entry;

    /// <summary>The entry this silo's calls run into.</summary>
    public LostDirectoryEntry? Entry
    {
        get => Volatile.Read(ref entry);
        set => Volatile.Write(ref entry, value);
    }
}

/// <summary>Applies a <see cref="LostDirectoryEntry"/> to the pod-hub calls leaving this silo.</summary>
internal sealed class LostEntryFilter(LostEntrySlot slot) : IOutgoingGrainCallFilter
{
    public async Task Invoke(IOutgoingGrainCallContext context)
    {
        if (slot.Entry is not { IsRestored: false } lost
            || !context.InterfaceName.Contains(nameof(IPodHubGrain), StringComparison.Ordinal)
            || context.TargetId.Key.ToString() != lost.Address)
        {
            await context.Invoke();
            return;
        }
        if (context.MethodName == nameof(IPodHubGrain.Deliver))
        {
            lost.CountRefusal();
            throw new PodHubNotHereException(lost.Address, "a throw-away activation");
        }
        if (context.MethodName != nameof(IPodHubGrain.Attach))
        {
            await context.Invoke();
            return;
        }
        await lost.Released.Await();
        await context.Invoke();
        lost.Restore();
    }
}

/// <summary>
/// Multi-silo silos (no memory stream) that route like production, with the question round at test
/// cadence and its verdicts recorded.
/// </summary>
public class QuickAuditConfigurator : MultiSiloClaimHoldConfigurator
{
    /// <summary>
    /// 🚨 The shared rig declares <c>cache</c> client-hosted, and a push to a client-hosted address is
    /// published or dropped, never refused. This cluster has no client, and production declares none.
    /// </summary>
    protected override MeshBuilder ConfigureAdditional(MeshBuilder builder)
    {
        builder.ClientHostedAddressTypes.Clear();
        return base.ConfigureAdditional(builder);
    }

    /// <inheritdoc />
    public override void Configure(ISiloBuilder siloBuilder)
    {
        base.Configure(siloBuilder);
        siloBuilder.Services.AddSingleton<LostEntrySlot>();
        siloBuilder.AddOutgoingGrainCallFilter<LostEntryFilter>();
        var verdicts = new AuditVerdicts();
        siloBuilder.Services.AddSingleton(verdicts);
        siloBuilder.Services.AddSingleton(new UnservedAddressAuditOptions
        {
            Grace = TimeSpan.FromSeconds(3),
            RoundInterval = TimeSpan.FromSeconds(1),
            MaxOffset = TimeSpan.FromMilliseconds(500),
            OnVerdict = (address, verdict) => verdicts.Heard.OnNext((address, verdict)),
        });
    }
}

/// <summary>The verdicts one silo's router reached. One instance per silo, never static.</summary>
internal sealed class AuditVerdicts
{
    /// <summary>Every verdict so far, replayed.</summary>
    public ReplaySubject<(string Address, UnservedAddressVerdict Verdict)> Heard { get; } = new();
}

/// <summary>
/// <b>#10443, the safety net.</b> The router ends a subscription when every member process says it does
/// not host the subscriber. If that verdict were ever wrong, a LIVE subscriber would lose its
/// server-side stream while it cannot be reached, so not even the end of the stream is announced to it.
/// It must get its stream back by itself: its next heartbeat names a stream the owner no longer serves,
/// and the owner's answer makes it subscribe again (#6047).
/// </summary>
public class ALiveSubscriberDroppedByMistakeResubscribesTest(ALiveSubscriberDroppedByMistakeResubscribesTest.Cluster mesh)
    : IClassFixture<ALiveSubscriberDroppedByMistakeResubscribesTest.Cluster>
{
    [Fact(Timeout = 180_000)]
    public async Task AnUnreachableButLiveSubscriber_WhoseStreamWasEvicted_ReceivesTheNextWrite()
    {
        var ct = TestContext.Current.CancellationToken;
        using var held = await HeldRead.Arrange(
            mesh, GoneProcessCase.Owner, GoneProcessCase.Holder, "dropped-by-mistake", ct);
        var workspace = GoneProcessCase.OwnerWorkspace(mesh, held);
        var subscriber = GoneProcessCase.Subscriber(mesh);

        var entry = GoneProcessCase.LoseTheHoldersEntry(mesh);
        workspace.EvictClientSubscriptions(subscriber.ToString()).Should().BeGreaterThan(0,
            "the owner served a stream to the holder's cache, and this drops it as a wrong verdict would");
        await held.WriteFrom(mesh, GoneProcessCase.Owner, "v2").Should().Within(TestTimeouts.Convergence)
            .Emit("the owner takes a write the dropped subscriber cannot see", ct);
        // PREMISE: the subscriber really is unreachable. Three heartbeats pass and nothing gets through.
        await held.Stream.Where(n => n.Name == "v2")
            .Should().NotEmit(FaultInjectionCluster.Heartbeat * 3, "nothing can be delivered to the subscriber", ct);
        entry.Refused.Should().BeGreaterThan(0, "or this case made nothing unreachable");

        entry.Release();
        GoneProcessCase.HolderRouting(mesh).ReportRefusedReply(subscriber);

        await held.Delivers("v2").Should().Within(TestTimeouts.Convergence)
            .Emit("a live subscriber whose stream was dropped by mistake asks again and catches up", ct);
    }

    /// <summary>Two silos without a memory stream, whose claims can be held.</summary>
    public class Cluster : FaultInjectionCluster
    {
        /// <inheritdoc />
        protected override Type SiloConfiguratorType => typeof(QuickAuditConfigurator);
    }
}

/// <summary>
/// <b>#10443, the other half: a LIVE process that cannot be reached keeps its subscriptions.</b> Its
/// directory entry is lost and its re-attach is held, so every push is refused exactly like a push to a
/// gone process (#2756, #2938, #8891). The router asks, that process answers that it hosts the address,
/// and nothing is dropped. Once it can attach again, the pushes arrive. (That the ANSWER makes it attach
/// is <see cref="ALostEntryIsRestoredByTheQuestionTest"/>: here a refused reply does it as well.)
/// </summary>
public class ALiveUnreachableProcessKeepsItsSubscriptionsTest(ALiveUnreachableProcessKeepsItsSubscriptionsTest.Cluster mesh)
    : IClassFixture<ALiveUnreachableProcessKeepsItsSubscriptionsTest.Cluster>
{
    [Fact(Timeout = 240_000)]
    public async Task ALiveSubscriberThatStaysUnreachable_IsAskedAbout_AndNeverDropped()
    {
        var ct = TestContext.Current.CancellationToken;
        using var held = await HeldRead.Arrange(
            mesh, GoneProcessCase.Owner, GoneProcessCase.Holder, "live-unreachable", ct);
        var workspace = GoneProcessCase.OwnerWorkspace(mesh, held);
        var subscriber = GoneProcessCase.Subscriber(mesh).ToString();
        var verdicts = mesh.Silo(GoneProcessCase.Owner).GetRequiredService<AuditVerdicts>().Heard
            .Where(v => v.Address == subscriber).Select(v => v.Verdict);

        var entry = GoneProcessCase.LoseTheHoldersEntry(mesh);
        using var writing = GoneProcessCase.KeepWriting(mesh, held);
        await verdicts.Where(v => v == UnservedAddressVerdict.Hosted).Skip(2)
            .Should().Within(TimeSpan.FromSeconds(60))
            .Emit("three rounds ask about the refused address, and its live process says it hosts it", ct);
        workspace.ClientSubscriptionsEvicted.Should().Be(0, "it was asked about, and left alone");
        entry.Release();

        await held.Stream.Where(n => n.Name?.StartsWith('w') == true)
            .Should().Within(TestTimeouts.Convergence)
            .Emit("the process attaches again and the pushes reach the same subscription", ct);
        workspace.ClientSubscriptionsEvicted.Should().Be(0,
            "a live process that is only unreachable must never lose its subscriptions (#2756)");
        (await verdicts.TakeUntil(Observable.Timer(TimeSpan.FromMilliseconds(100))).ToList().Await(ct))
            .Should().NotContain(UnservedAddressVerdict.Gone, "a hosted address is never judged gone");
    }

    /// <summary>Its own cluster: the case strands a claim.</summary>
    public class Cluster : FaultInjectionCluster
    {
        /// <inheritdoc />
        protected override Type SiloConfiguratorType => typeof(QuickAuditConfigurator);
    }
}

/// <summary>
/// <b>#10443: the question restores a lost entry that only PUSHES run into.</b> A refused reply makes the
/// hub that waits for it claim its address again (#8891). Nobody waits for a push, so an entry that only
/// pushes missed stayed lost until the next membership change. The process that answers "I host it" now
/// claims it.
/// </summary>
public class ALostEntryIsRestoredByTheQuestionTest(ALostEntryIsRestoredByTheQuestionTest.Cluster mesh)
    : IClassFixture<ALostEntryIsRestoredByTheQuestionTest.Cluster>
{
    [Fact(Timeout = 120_000)]
    public async Task PushesToALiveHubWhoseEntryIsLost_ArriveAgain_WithNoMembershipChange()
    {
        var ct = TestContext.Current.CancellationToken;
        var target = new Address(OrleansTestMeshExtensions.SiloHostedStreamRoutedType, $"pushed-{Guid.NewGuid():N}");
        var sender = new Address(OrleansTestMeshExtensions.SiloHostedStreamRoutedType, $"pusher-{Guid.NewGuid():N}");
        var arrived = new Subject<IMessageDelivery>();
        var routing = GoneProcessCase.HolderRouting(mesh);
        using var registration = routing.RegisterStream(target, (d, _) =>
        {
            arrived.OnNext(d);
            return Observable.Return(d.Processed());
        });
        await (routing.PodHubClaimSettled(target) ?? Observable.Return(System.Reactive.Unit.Default))
            .Take(1).Should().Within(TestTimeouts.Convergence).Emit("the hub's claim lands", ct);

        var entry = GoneProcessCase.LoseTheEntryOf(mesh, target.ToString());
        entry.Release();
        var pusher = mesh.Hub(GoneProcessCase.Owner).ServiceProvider.GetRequiredService<IRoutingService>();
        using var pushing = Observable.Interval(TimeSpan.FromMilliseconds(250))
            .Select(_ => pusher.DeliverMessage(new MessageDelivery<PingRequest>(
                    new PingRequest(), new PostOptions(sender).WithTarget(target),
                    System.Text.Json.JsonSerializerOptions.Default).Package())
                .Catch<IMessageDelivery, Exception>(_ => Observable.Empty<IMessageDelivery>()))
            .Concat()
            .Subscribe();

        await arrived.Take(1).Should().Within(TimeSpan.FromSeconds(30))
            .Emit("the hub's process said it hosts the address, so it must have claimed it again", ct);
        entry.Refused.Should().BeGreaterThan(0, "or the entry was never missed");
    }

    /// <summary>Its own cluster: the case loses an entry.</summary>
    public class Cluster : FaultInjectionCluster
    {
        /// <inheritdoc />
        protected override Type SiloConfiguratorType => typeof(QuickAuditConfigurator);
    }
}

/// <summary>
/// <b>#10443: the sender drops its subscription once the subscriber's process is gone.</b> The holder's
/// process is killed, so nobody releases its address and no tombstone exists. Every later push is
/// refused. Before the fix the refusal stayed transient for ever, and the owner pushed to the gone
/// process on every change.
/// </summary>
public class AGoneProcessEndsItsSubscriptionsTest(AGoneProcessEndsItsSubscriptionsTest.Cluster mesh)
    : IClassFixture<AGoneProcessEndsItsSubscriptionsTest.Cluster>
{
    /// <summary>Long against the grace, one question round and the next push.</summary>
    private static readonly TimeSpan Ended = TimeSpan.FromSeconds(60);

    [Fact(Timeout = 240_000)]
    public async Task ASubscriberWhoseProcessWasKilled_IsDroppedByTheOwner()
    {
        var ct = TestContext.Current.CancellationToken;
        using var held = await HeldRead.Arrange(
            mesh, GoneProcessCase.Owner, GoneProcessCase.Holder, "gone-process", ct);
        var workspace = GoneProcessCase.OwnerWorkspace(mesh, held);

        await mesh.Kill(GoneProcessCase.Holder);

        // The node keeps changing, as the nodes in the report did.
        using var writing = GoneProcessCase.KeepWriting(mesh, held);

        await Observable.Interval(TimeSpan.FromMilliseconds(250))
            .Where(_ => workspace.ClientSubscriptionsEvicted > 0)
            .Should().Within(Ended)
            .Emit("the owner must drop the stream of a subscriber no process hosts any more, instead of "
                  + "pushing every change to it for ever (#10443)", ct);
    }

    /// <summary>Its own cluster: the case kills a silo.</summary>
    public class Cluster : FaultInjectionCluster
    {
        /// <inheritdoc />
        protected override Type SiloConfiguratorType => typeof(QuickAuditConfigurator);
    }
}
