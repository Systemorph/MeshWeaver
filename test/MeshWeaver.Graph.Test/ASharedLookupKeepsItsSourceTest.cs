using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// MeshWeaver#10223 — two caches share one live stream between readers that come and go. A reader that
/// arrived while the last one was leaving was handed the connection that was closing: it got the old
/// value and then nothing more, with no error. Between threads that window is a few instructions wide.
/// Here the arrival comes from inside the source's own release, which is in the window every time.
/// </summary>
public class ASharedLookupKeepsItsSourceTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    /// <summary>A live source whose every release runs <paramref name="duringRelease"/>.</summary>
    private static IObservable<T> Releasing<T>(Subject<T> live, T first, Action duringRelease)
    {
        return Observable.Create<T>(observer =>
        {
            var upstream = live.StartWith(first).Subscribe(observer);
            return Disposable.Create(() =>
            {
                upstream.Dispose();
                duringRelease();
            });
        });
    }

    private static QueryResultChange<MeshNode> Partitions(string activityParent) => new()
    {
        ChangeType = QueryChangeType.Initial,
        Items =
        [
            new MeshNode("Acme", "Admin/Partition")
            {
                NodeType = "Partition",
                Content = new PartitionDefinition { Namespace = "Acme", DefaultActivityParentPath = activityParent },
            },
        ],
    };

    /// <summary>The partition lookup keeps following the partitions.</summary>
    [Fact]
    public void APartitionReaderThatArrivesDuringARelease_StillSeesLaterChanges()
    {
        var live = new Subject<QueryResultChange<MeshNode>>();
        var seen = new List<string?>();
        IDisposable? second = null;
        PartitionRegistry? registry = null;
        registry = new PartitionRegistry(Mesh)
        {
            OpenQueryOverride = () => Releasing(live, Partitions("before"), () =>
                second ??= registry?.GetPartition("Acme").Subscribe(p => seen.Add(p?.DefaultActivityParentPath))),
        };

        registry.GetPartition("Acme").Take(1).Subscribe(_ => { }).Dispose();
        live.OnNext(Partitions("after"));

        second.Should().NotBeNull("the premise: the second reader arrived during the release");
        seen.Should().Contain("after", "a reader that stays follows the partitions");
        second?.Dispose();
        live.HasObservers.Should().BeFalse("the last reader leaving releases the query");
    }

    /// <summary>The deck's slide list keeps following the deck.</summary>
    [Fact]
    public void ASlideReaderThatArrivesDuringARelease_StillSeesLaterChanges()
    {
        // The deck node is one of the two inputs of the slide list; holding it is enough to see whether
        // the list still has a source. The slides come from the real mesh service.
        var deck = new Subject<MeshNode?>();
        IDisposable? second = null;
        DeckSlidesCache? cache = null;
        cache = new DeckSlidesCache(
            () => Mesh.ServiceProvider.GetRequiredService<IMeshService>(),
            _ => Releasing(deck, null, () => second ??= cache?.GetOrderedSlides("NoSuchDeck").Subscribe(_ => { })),
            () => Mesh.JsonSerializerOptions);

        cache.GetOrderedSlides("NoSuchDeck").Subscribe(_ => { }).Dispose();

        second.Should().NotBeNull("the premise: the second reader arrived during the release");
        deck.HasObservers.Should().BeTrue("a reader that stays has a source");
        second?.Dispose();
        deck.HasObservers.Should().BeFalse("the last reader leaving releases the source");
    }
}
