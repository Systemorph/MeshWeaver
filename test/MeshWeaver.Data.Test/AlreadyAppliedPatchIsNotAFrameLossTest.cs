using System.Collections.Concurrent;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using MeshWeaver.Fixture;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Data.Test;

/// <summary>
/// Systemorph/MeshWeaver#8779. A Patch that reaches a mirror AFTER the mirror's clock already stands
/// on that Patch's own version — a redelivered frame, or a frame whose resync Full overtook it — has a
/// broken chain (its <c>BasedOnVersion</c> is older than the mirror's current version) but proves no
/// loss: the state at that version already contains it. Before the fix the mirror called it a frame
/// loss and re-asked for a snapshot; on production every backlogged patch behind such a Full did the
/// same, a self-sustaining resync storm (~7,300 lines in 30 min on one pod, every sampled line with
/// incoming == last applied).
///
/// <para>The test redelivers exactly one owner Patch, so the mirror sees the same frame twice, and
/// pins both sides of the rule: the repeat re-asks for NOTHING, and a genuinely new frame after it
/// still applies — the chain the owner built stays intact.</para>
/// </summary>
public class AlreadyAppliedPatchIsNotAFrameLossTest(ITestOutputHelper output) : HubTestBase(output)
{
    private int redelivered;
    private readonly ConcurrentQueue<SubscribeRequest> subscribeRequests = new();
    private readonly ConcurrentQueue<string> received = new();

    protected override MessageHubConfiguration ConfigureHost(MessageHubConfiguration configuration)
        => base.ConfigureHost(configuration)
            .AddData(data => data.AddSource(ds => ds
                .WithType<MyData>(t => t.WithKey(d => d.Id))))
            // THE REDELIVERY: the first Patch frame the owner sends is posted a second time, as a fresh
            // delivery to the same target right behind the first — the mirror applies it, then meets
            // it again. (Re-invoking the pipeline with the same envelope delivers nothing: measured.)
            .AddPostPipeline(p => p.AddPipeline((d, next) =>
            {
                var result = next.Invoke(d);
                // A delivery on the owner's post pipeline always names its target; one that did not
                // would simply not be redelivered, and the assertion on `redelivered` below says so.
                if (d.Message is DataChangedEvent { ChangeType: ChangeType.Patch } patch
                    && d.Target is { } target
                    && Interlocked.Exchange(ref redelivered, 1) == 0)
                    p.Hub.Post(patch, o => o.WithTarget(target).WithProperties(d.Properties));
                return result;
            }));

    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration)
        => base.ConfigureClient(configuration)
            .AddData(data => data.AddSource(ds => ds
                .WithType<MyData>(t => t.WithKey(d => d.Id))))
            .AddDeliveryPipeline(p => p.AddPipeline((d, ct, next) =>
            {
                if (d.Message is DataChangedEvent e)
                    received.Enqueue($"{d.Id} {e.ChangeType} v{e.Version} basedOn v{e.BasedOnVersion}");
                return next(d, ct);
            }))
            .AddPostPipeline(p => p.AddPipeline((d, next) =>
            {
                if (d.Message is SubscribeRequest sr)
                    subscribeRequests.Enqueue(sr);
                return next.Invoke(d);
            }));

    [HubFact]
    public async Task ARepeatedPatch_ReAsksForNothing_AndTheNextFrameStillApplies()
    {
        var host = GetHost();
        var client = GetClient();
        var accessService = host.ServiceProvider.GetRequiredService<AccessService>();
        accessService.SetContext(new AccessContext { ObjectId = "alice", Name = "Alice" });
        var collectionName = host.GetWorkspace().DataContext.GetTypeSource(typeof(MyData))!.CollectionName;

        var mirror = client.GetWorkspace()
            .GetRemoteStream<EntityStore>(CreateHostAddress(), new CollectionsReference(collectionName));
        await mirror.Should().Within(10.Seconds()).Emit();

        int Count(EntityStore? store) => store?.Collections.GetValueOrDefault(collectionName) is { } coll
            ? coll.Instances.Values.OfType<MyData>().Count(d => d.Text?.StartsWith("value-") == true)
            : 0;

        // The patch the pipeline redelivers.
        host.Post(new DataChangeRequest().WithUpdates(new MyData("doc-1", "value-1")),
            o => o.WithAccessContext(accessService.Context!));
        await mirror.Where(ci => Count(ci.Value) == 1).Take(1).Should().Within(TestTimeouts.Convergence).Emit();
        await Observable.Interval(TimeSpan.FromMilliseconds(20))
            .Where(_ => Volatile.Read(ref redelivered) == 1)
            .Take(1).Should().Within(TestTimeouts.Convergence).Emit();

        // A genuinely new frame, chained onto the redelivered one's version. Its arrival is ordered
        // AFTER the repeat (same owner → mirror pipeline), so when it is visible the repeat has been
        // read — and a re-ask, had the repeat earned one, was posted before it.
        host.Post(new DataChangeRequest().WithUpdates(new MyData("doc-2", "value-2")),
            o => o.WithAccessContext(accessService.Context!));
        await mirror.Where(ci => Count(ci.Value) == 2).Take(1).Should().Within(TestTimeouts.Convergence).Emit();

        foreach (var r in received)
            Output.WriteLine($"mirror received {r}");
        Output.WriteLine($"subscribe requests posted by the mirror: {subscribeRequests.Count}");
        Volatile.Read(ref redelivered).Should().Be(1,
            "the pipeline must really have redelivered a Patch — otherwise this test proves nothing");
        subscribeRequests.Count.Should().Be(1,
            "a Patch the mirror already holds is not a lost frame — only the initial subscribe may be posted, never a re-ask");
    }
}
