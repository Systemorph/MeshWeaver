using System.Collections.Concurrent;
using System.Reactive;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using MeshWeaver.Fixture;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Data.Test;

/// <summary>
/// AN ACK MUST NOT OVERTAKE ITS ANSWER ON THE SUBSCRIBER SIDE EITHER — Systemorph/MeshWeaver#8766.
///
/// <para><see cref="StreamResyncAnswerInFlightTest"/> proves the OWNER posts a re-subscribe's
/// acknowledgement only after the snapshot answering it (#3058). That ordering holds on the wire,
/// and was lost again one hop later: the acknowledgement completes the re-ask's callback on the
/// subscriber's HOST hub, while the answering Full is routed into the mirror's own
/// <c>sync/{id}</c> hub and waits there behind every frame that reached it first. On a hot stream
/// that queue is deep, so the mirror counted the ack as "acknowledged and no snapshot followed"
/// while the snapshot sat a few entries further down its own queue, re-asked on the next queued
/// frame, and did it again — measured on memex-cloud 2026-12-04 18:42:06: three acks in 41 ms on a
/// layout area at frame v221072, <c>StreamNotConvergingException</c>, and every Blazor view bound to
/// the area logged the fault.</para>
///
/// <para><b>What this test injects.</b> After a real wire loss starts the resync, everything the
/// owner sends this mirror is held in the order it was posted — the frames emitted before the owner
/// answered, the answering Full, and its acknowledgement. The mirror's own hub is then BLOCKED and
/// the held deliveries are handed to the subscriber's host in that order, so the host processes the
/// acknowledgement while the frames and the Full are still queued on the blocked stream: exactly the
/// state a busy stream is in. Then the stream is released.</para>
///
/// <para>Pre-fix, the acknowledgement re-opens the resync gate on the host's turn, the first queued
/// frame re-proves "no base" and posts a SECOND re-ask although the first one's answer is the very
/// next thing in the queue. Post-fix the verdict is read on the stream's own queue, behind the Full:
/// the mirror asks once and converges.</para>
/// </summary>
public class StreamResyncAckBehindQueuedFramesTest(ITestOutputHelper output) : HubTestBase(output)
{
    /// <summary>The stream carrying the mirror, learned from its initial Full.</summary>
    private volatile string? mirrorStreamId;

    /// <summary>The subscriber every injection is scoped to.</summary>
    private volatile Address? subscriber;

    /// <summary>Patch frames the owner has emitted on the mirror's stream.</summary>
    private int patchFramesSeen;

    /// <summary>1 once the wire has eaten its one patch — the loss that starts the resync.</summary>
    private int dropped;

    /// <summary>True from the frame AFTER the one that proves the gap: from then on, every frame and
    /// acknowledgement for the mirror is held, in posting order.</summary>
    private volatile bool holding;

    /// <summary>Turned off for the release, so nothing posted later is held.</summary>
    private volatile bool holdingEnabled = true;

    /// <summary>What the owner sent the mirror while it was held, in the order it was posted.</summary>
    private readonly ConcurrentQueue<IMessageDelivery> held = new();

    /// <summary>Fires with the number of held re-assert Fulls.</summary>
    private readonly ReplaySubject<int> heldFulls = new(8);
    private int heldFullCount;

    /// <summary>Fires with the number of held acknowledgements.</summary>
    private readonly ReplaySubject<int> heldAcks = new(8);
    private int heldAckCount;

    /// <summary>Fires with the number of held patches.</summary>
    private readonly ReplaySubject<int> heldPatches = new(16);
    private int heldPatchCount;

    /// <summary>Fresh-snapshot requests the mirror posted after the loss — THE discriminator.</summary>
    private int reAsks;

    /// <summary>1 once the test releases the mirror's deliberately parked hub.</summary>
    private int mirrorReleased;

    /// <summary>The mirror's terminal error, if any. Must stay null.</summary>
    private volatile Exception? mirrorFault;

    protected override MessageHubConfiguration ConfigureHost(MessageHubConfiguration configuration)
        => base.ConfigureHost(configuration)
            .AddData(data => data.AddSource(ds => ds
                .WithType<MyData>(t => t.WithKey(d => d.Id))))
            .AddPostPipeline(p => p.AddPipeline((d, next) =>
            {
                if (subscriber is null || !Equals(d.Target, subscriber))
                    return next.Invoke(d);

                if (d.Message is SubscribeAck)
                {
                    if (!holding || !holdingEnabled)
                        return next.Invoke(d);
                    held.Enqueue(d);
                    heldAcks.OnNext(Interlocked.Increment(ref heldAckCount));
                    return d.Ignored();
                }

                if (d.Message is not DataChangedEvent evt)
                    return next.Invoke(d);
                if (evt.ChangeType == ChangeType.Full && mirrorStreamId is null)
                {
                    mirrorStreamId = evt.StreamId;
                    return next.Invoke(d);
                }
                if (evt.StreamId != mirrorStreamId)
                    return next.Invoke(d);

                if (holding && holdingEnabled)
                {
                    held.Enqueue(d);
                    if (evt.ChangeType == ChangeType.Full)
                        heldFulls.OnNext(Interlocked.Increment(ref heldFullCount));
                    else
                        heldPatches.OnNext(Interlocked.Increment(ref heldPatchCount));
                    return d.Ignored();
                }

                if (evt.ChangeType == ChangeType.Patch)
                {
                    var n = Interlocked.Increment(ref patchFramesSeen);
                    // The wire loss: the SECOND patch never arrives.
                    if (n == 2 && Interlocked.Exchange(ref dropped, 1) == 0)
                        return d.Ignored();
                    // The third patch proves the gap and is delivered; everything after it is held.
                    if (n == 3)
                        holding = true;
                }
                return next.Invoke(d);
            }));

    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration)
        => base.ConfigureClient(configuration)
            .AddData(data => data.AddSource(ds => ds
                .WithType<MyData>(t => t.WithKey(d => d.Id))))
            .AddPostPipeline(p => p.AddPipeline((d, next) =>
            {
                if (d.Message is SubscribeRequest request
                    && Volatile.Read(ref dropped) == 1
                    && request.StreamId == mirrorStreamId)
                    Interlocked.Increment(ref reAsks);
                return next.Invoke(d);
            }));

    /// <summary>
    /// An answer queued behind the stream's own frames is an answer, not a lost one: the mirror asks
    /// once, never faults, and converges.
    /// </summary>
    [HubFact]
    public async Task AnAckThatReachesTheHostAheadOfItsQueuedAnswer_IsNotCountedAsUnanswered()
    {
        var host = GetHost();
        var client = GetClient();
        subscriber = client.Address;
        var accessService = host.ServiceProvider.GetRequiredService<AccessService>();
        accessService.SetContext(new AccessContext { ObjectId = "alice", Name = "Alice" });

        var collectionName = host.GetWorkspace().DataContext.GetTypeSource(typeof(MyData))!.CollectionName;
        var clientStream = client.GetWorkspace()
            .GetRemoteStream<EntityStore>(CreateHostAddress(), new CollectionsReference(collectionName));
        await clientStream.Should().Within(10.Seconds()).Emit();
        using var faultWatch = clientStream.Subscribe(_ => { }, ex => mirrorFault = ex);

        // p1 lands, p2 is eaten by the wire, p3 proves the gap → the one re-ask. Posted in one burst
        // so the owner emits the follow-up frames p4..p6 BEFORE it answers that re-ask: the queue a
        // hot stream really has in front of its answer.
        for (var i = 1; i <= 6; i++)
            host.Post(
                new DataChangeRequest().WithUpdates(new MyData($"doc-{i}", $"value-{i}")),
                o => o.WithAccessContext(accessService.Context!));

        await heldFulls.Where(n => n >= 1).Take(1).Should().Within(15.Seconds())
            .Emit("the owner must answer the re-ask with a re-assert snapshot");
        await heldAcks.Where(n => n >= 1).Take(1).Should().Within(15.Seconds())
            .Emit("the owner acknowledges the re-ask after posting its answer");
        await heldPatches.Where(n => n >= 1).Take(1).Should().Within(15.Seconds())
            .Emit("frames emitted ahead of the answer must be queued in front of it — otherwise "
                + "there is nothing for the acknowledgement to overtake");
        Volatile.Read(ref reAsks).Should().Be(1, "one gap, one outstanding re-ask");

        // ── BLOCK THE MIRROR'S OWN HUB ─────────────────────────────────────────────────────────
        // A deliberately parked worker: released through a volatile int polled under a bounded
        // SpinUntil, written in a `finally` so a throwing assertion never strands it.
        var entered = new AsyncSubject<Unit>();
        clientStream.Hub.InvokeAsync(() =>
        {
            entered.OnNext(Unit.Default);
            entered.OnCompleted();
            SpinWait.SpinUntil(() => Volatile.Read(ref mirrorReleased) == 1, TimeSpan.FromSeconds(30));
        });
        try
        {
            await entered.Should().Within(10.Seconds()).Emit("the mirror's hub must be held busy");

            // ── HAND THE HELD WIRE TO THE SUBSCRIBER, IN POSTING ORDER ─────────────────────────
            holdingEnabled = false;
            var order = held.Select(d => d.Message switch
            {
                SubscribeAck => "ack",
                DataChangedEvent { ChangeType: ChangeType.Full } => "Full",
                _ => "patch",
            }).ToArray();
            Output.WriteLine($"held wire order: {string.Join(", ", order)}");
            // The order IS the scenario: a patch queued ahead of the answering Full, and the Full
            // ahead of its ack. Without it the pre-fix tree would pass here, so it is asserted.
            var firstFull = Array.IndexOf(order, "Full");
            var firstAck = Array.IndexOf(order, "ack");
            firstFull.Should().BeGreaterThan(0,
                "at least one patch must be queued ahead of the answering Full — that queued frame "
                + "is what earns the miscounted re-ask on the pre-fix tree");
            order.Take(firstFull).Should().OnlyContain(kind => kind == "patch",
                "everything ahead of the answer must be the owner's own frames");
            firstAck.Should().BeGreaterThan(firstFull,
                "the owner posts the acknowledgement after the Full answering it (#3058)");
            while (held.TryDequeue(out var delivery))
                ((MessageHub)client).DeliverMessage(delivery);

            // Let the HOST work through everything it was handed — the acknowledgement included —
            // while the frames and the Full still sit on the blocked stream.
            var hostDrained = new AsyncSubject<Unit>();
            client.InvokeAsync(() =>
            {
                hostDrained.OnNext(Unit.Default);
                hostDrained.OnCompleted();
            });
            await hostDrained.Should().Within(10.Seconds()).Emit("the host must drain its queue");
        }
        finally
        {
            Volatile.Write(ref mirrorReleased, 1);
        }

        // Converges on the answer that was queued all along: every document is there.
        await clientStream
            .Where(ci => ci.Value?.Collections.GetValueOrDefault(collectionName) is { } coll
                && Enumerable.Range(1, 6).All(i => coll.Instances.Values.OfType<MyData>().Any(x => x.Id == $"doc-{i}")))
            .Take(1)
            .Should().Within(20.Seconds())
            .Emit("the queued answer must land and re-base the mirror");

        Volatile.Read(ref reAsks).Should().Be(1,
            "the acknowledgement reached the host while its answer was still queued on the mirror's "
            + "own hub — that ask was answered, so no frame queued ahead of the answer may earn a "
            + "second one. Asking again per queued frame is what drove the give-up to its bound in "
            + "41 ms on a hot layout area and faulted every view bound to it");
        mirrorFault.Should().BeNull("an answer that is merely queued must never fault the mirror");

        // Still a live mirror: the next write converges.
        host.Post(
            new DataChangeRequest().WithUpdates(new MyData("doc-7", "value-7")),
            o => o.WithAccessContext(accessService.Context!));
        await clientStream
            .Where(ci => ci.Value?.Collections.GetValueOrDefault(collectionName) is { } coll
                && coll.Instances.Values.OfType<MyData>().Any(x => x.Id == "doc-7"))
            .Take(1)
            .Should().Within(TestTimeouts.CrossSilo)
            .Emit("the mirror must keep tracking its owner afterwards");
        mirrorFault.Should().BeNull();
    }
}
