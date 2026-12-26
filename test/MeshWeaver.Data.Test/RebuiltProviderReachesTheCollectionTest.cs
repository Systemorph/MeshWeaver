using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Messaging;
using Microsoft.Reactive.Testing;
using Xunit;

namespace MeshWeaver.Data.Test;

/// <summary>
/// MeshWeaver#10223 — "stale until the provider is rebuilt" is a promise the data source can keep only
/// when the rebuild asks the provider's SOURCE again. These tests follow a fault to the collection a
/// reader sees: the rows of the rebuilt provider arrive, and a provider that hands back a stream it
/// kept from before the fault gets that old fault at every attempt, whatever its source answers now.
/// </summary>
public class RebuiltProviderReachesTheCollectionTest(ITestOutputHelper output) : HubTestBase(output)
{
    private sealed record Row(string Id);

    /// <summary>Runs the rebuild delays; nothing in these tests waits on a clock.</summary>
    private readonly TestScheduler clock = new();

    private ImmutableList<Subject<IEnumerable<Row>>> opened = [];
    private int builds;
    private volatile bool faulted;
    private IObservable<IEnumerable<Row>>? kept;

    /// <inheritdoc />
    protected override MessageHubConfiguration ConfigureHost(MessageHubConfiguration configuration)
        => base.ConfigureHost(configuration)
            .AddData(data => data.WithVirtualDataSource("rows", source =>
            {
                source.ProviderRetryScheduler = clock;
                return source.WithVirtualType<Row>(_ =>
                {
                    Interlocked.Increment(ref builds);
                    return kept ?? Open();
                });
            }));

    /// <summary>Each subscription opens the source anew; before the fault an opening starts with one row.</summary>
    private IObservable<IEnumerable<Row>> Open() => Observable.Defer(() =>
    {
        var rows = new Subject<IEnumerable<Row>>();
        ImmutableInterlocked.Update(ref opened, list => list.Add(rows));
        return !faulted ? rows.StartWith([new Row("before")]) : rows.AsObservable();
    });

    private static IObservable<string> Collection(IMessageHub hub) =>
        (hub.GetWorkspace().GetStream(new CollectionReference(nameof(Row)))
            ?? throw new InvalidOperationException("the hub serves no collection of rows"))
        .Select(change => string.Join(",", change.Value?.Instances.Values.OfType<Row>().Select(row => row.Id) ?? []));

    private async Task<IMessageHub> StartThenTimeOut()
    {
        var hub = GetHost();
        await Collection(hub).Should().Within(TestTimeouts.Convergence).Match(ids => ids == "before",
            "the hub starts and serves its row", TestContext.Current.CancellationToken);
        // The hub's initialization reads the provider once and lets go of it; the subscription that
        // carries later rows is the one that stays, and the one the fault has to reach.
        await Observable.Interval(TimeSpan.FromMilliseconds(20)).StartWith(0L)
            .Select(_ => opened.Any(rows => rows.HasObservers))
            .Should().Within(TestTimeouts.Convergence).Match(open => open,
                "the data source follows its provider", TestContext.Current.CancellationToken);
        faulted = true;
        foreach (var rows in opened)
            rows.OnError(new TimeoutException("no response received within 00:01:00"));
        return hub;
    }

    /// <summary>The rows the rebuilt provider answers with reach the collection.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AfterATimeout_TheRebuiltProvidersRows_ReachTheCollection()
    {
        var hub = await StartThenTimeOut();
        var beforeTheRebuild = opened.Count;

        clock.AdvanceBy(VirtualDataSource.ProviderRetryDelay(1).Ticks);

        opened.Count.Should().Be(beforeTheRebuild + 1, "the first rebuild asks the source again");
        opened[^1].OnNext([new Row("after")]);
        await Collection(hub).Should().Within(TestTimeouts.Convergence).Match(ids => ids == "after",
            "the collection follows the rebuilt provider", TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A provider that keeps its own replayed stream is never rebuilt: every attempt ends at once with
    /// the first fault. The first fault and five rebuilds fit into 31 seconds, as in the report.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AProviderThatKeepsItsFaultedStream_NeverRecovers()
    {
        var keptStream = Open().Replay(1).RefCount();
        kept = keptStream;
        var hub = await StartThenTimeOut();
        var openedBefore = opened.Count;
        var buildsBefore = builds;

        for (var attempt = 1; attempt <= 6; attempt++)
            clock.AdvanceBy(VirtualDataSource.ProviderRetryDelay(attempt).Ticks);

        builds.Should().Be(buildsBefore + 6, "the data source did ask the provider again, six times");
        opened.Count.Should().Be(openedBefore, "but the provider never asked its source again");

        Exception? replayed = null;
        using var late = keptStream.Subscribe(_ => { }, fault => replayed = fault);
        replayed.Should().BeOfType<TimeoutException>("the kept stream still answers with the first fault");
        await Collection(hub).Should().Within(TestTimeouts.Convergence).Match(ids => ids == "before",
            "the collection is where the fault left it", TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// At every start the initialization takes one value and leaves while the data source attaches for
    /// good. Whoever attaches must wait until the leaving is done: let in halfway, it can be handed the
    /// connection that is about to close, and its collection never changes again, with nothing logged.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public void AReaderThatArrivesWhileTheLastOneLeaves_WaitsForIt_AndFollowsTheProvider()
    {
        var rows = new Subject<IEnumerable<Row>>();
        var received = new ConcurrentQueue<string>();
        Thread? second = null;
        bool? letInHalfway = null;
        Func<IObservable<IEnumerable<Row>>> shared = Observable.Empty<IEnumerable<Row>>;
        var typeSource = new VirtualTypeSource<Row>(GetHost().GetWorkspace(), "probe", _ =>
            Observable.Create<IEnumerable<Row>>(observer =>
            {
                var upstream = rows.StartWith([new Row("first")]).Subscribe(observer);
                return Disposable.Create(() =>
                {
                    upstream.Dispose();
                    if (second is not null)
                        return;
                    // The first reader is leaving right now; the second one arrives.
                    second = new Thread(() => shared()
                        .Subscribe(list => received.Enqueue(string.Join(",", list.Select(row => row.Id)))))
                        { IsBackground = true };
                    second.Start();
                    SpinWait.SpinUntil(() => !received.IsEmpty
                        || second.ThreadState.HasFlag(ThreadState.WaitSleepJoin), TestTimeouts.Convergence);
                    letInHalfway = !received.IsEmpty;
                });
            }));

        shared = typeSource.StreamUpdates;

        using (typeSource.StreamUpdates().Take(1).Subscribe(_ => { })) { }

        second.Should().NotBeNull("the premise: the first reader let go of the provider");
        (second?.Join(TestTimeouts.Convergence) ?? false).Should().BeTrue("the second reader attaches");
        letInHalfway.Should().Be(false, "it waits until the first one has left");
        rows.OnNext([new Row("later")]);
        received.Should().Contain("later", "and it follows the provider");
    }
}
