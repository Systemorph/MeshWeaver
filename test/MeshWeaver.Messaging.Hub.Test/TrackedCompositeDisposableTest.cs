using System;
using System.Collections.Immutable;
using System.Reactive.Disposables;
using Xunit;

namespace MeshWeaver.Messaging.Hub.Test;

/// <summary>
/// <see cref="TrackedCompositeDisposable"/> keeps Rx's <see cref="CompositeDisposable"/> contract, which
/// callers depend on, and adds the running-entry report. The first attempt at naming a composite's
/// blocking entry (walking it from outside with <c>Remove</c>) left <c>IsDisposed</c> false while the
/// entries ran, and <c>OwnedConnectionExtensions</c> — which reads it inside an entry to tell an owner
/// release from a terminated chain — stopped telling its subscribers
/// (<c>InFlightCollectionReleasedWithItsHubTest</c> went red). Each rule is pinned here against Rx's
/// own type as the reference.
/// </summary>
public class TrackedCompositeDisposableTest
{
    /// <summary>Rx first, then the tracked one: both must read disposed from inside an entry.</summary>
    [Fact]
    public void IsDisposed_IsTrue_BeforeAnyEntryRuns_LikeRx()
    {
        bool? seenByRx = null;
        var rx = new CompositeDisposable();
        rx.Add(Disposable.Create(() => seenByRx = rx.IsDisposed));
        rx.Dispose();

        bool? seen = null;
        var tracked = new TrackedCompositeDisposable();
        tracked.Add(Disposable.Create(() => seen = tracked.IsDisposed));
        tracked.Dispose();

        seenByRx.Should().Be(true, "the reference behaviour");
        seen.Should().Be(true, "an entry reads IsDisposed to tell an owner release from a terminated chain");
    }

    [Fact]
    public void Add_AfterDispose_DisposesTheItemAtOnce()
    {
        var composite = new TrackedCompositeDisposable();
        composite.Dispose();
        var ran = 0;
        composite.Add(Disposable.Create(() => ran++));
        ran.Should().Be(1);
        composite.Count.Should().Be(0);
    }

    [Fact]
    public void Remove_DisposesWhatItRemoves_AndNothingOnceDisposed()
    {
        var ran = 0;
        var entry = Disposable.Create(() => ran++);
        var composite = new TrackedCompositeDisposable(entry);
        composite.Remove(entry).Should().BeTrue();
        ran.Should().Be(1);
        composite.Remove(entry).Should().BeFalse("it is no longer held");

        var late = Disposable.Create(() => ran++);
        composite.Add(late);
        composite.Dispose();
        ran.Should().Be(2);
        composite.Remove(late).Should().BeFalse("a disposed composite removes nothing");
        ran.Should().Be(2, "and disposes nothing twice");
        composite.Dispose();
        ran.Should().Be(2, "Dispose is idempotent");
    }

    /// <summary>Order kept, every entry runs once past a throwing one, and the fault still surfaces.</summary>
    [Fact]
    public void Dispose_RunsEveryEntryInOrder_PastAThrowingOne_ThenRethrows()
    {
        var order = ImmutableList<int>.Empty;
        var composite = new TrackedCompositeDisposable(
            Disposable.Create(() => order = order.Add(1)),
            Disposable.Create(() => throw new InvalidOperationException("entry fault")),
            Disposable.Create(() => order = order.Add(3)));

        var thrown = Record.Exception(composite.Dispose);

        thrown.Should().BeOfType<InvalidOperationException>("a caller that logs the fault must still see it");
        order.Should().Equal(1, 3);
        composite.DescribeRunningEntry().Should().BeNull("nothing is running once the walk returned");
    }

    private static void NamedCleanup() { }

    /// <summary>The report names the entry and its position while it runs, nested composites included.</summary>
    [Fact]
    public void DescribeRunningEntry_NamesThePositionAndTheDelegate_Nested()
    {
        string report = "";
        var outer = new TrackedCompositeDisposable(Disposable.Create(NamedCleanup));
        var inner = new TrackedCompositeDisposable(
            Disposable.Create(NamedCleanup),
            Disposable.Create(() => report = outer.DescribeRunningEntry() ?? "(nothing running)"));
        outer.Add(inner);

        outer.Dispose();

        report.Should().StartWith("entry 2/2: " + typeof(TrackedCompositeDisposable).FullName);
        report.Should().Contain(" → entry 2/2: ",
            "the nested composite reports its own running entry");
        report.Should().Contain(nameof(DescribeRunningEntry_NamesThePositionAndTheDelegate_Nested),
            "the running lambda is named by the method that declared it");
    }
}
