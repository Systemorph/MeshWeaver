using System;
using System.Collections.Generic;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Reactive.Assertions;
using Xunit;

namespace MeshWeaver.Messaging.Hub.Test;

/// <summary>The contract of <see cref="SharedLatestExtensions.ShareLatest{T}"/> (MeshWeaver#10223).</summary>
public class ShareLatestTest
{
    /// <summary>One subscription for all readers; the last one to leave releases it.</summary>
    [Fact]
    public void Readers_ShareOneSubscription_AndTheLastOneReleasesIt()
    {
        var live = new Subject<int>();
        var opens = 0;
        var shared = Observable.Defer(() => { opens++; return live; }).ShareLatest();
        var late = new List<int>();

        var first = shared.Subscribe(_ => { });
        live.OnNext(1);
        var second = shared.Subscribe(late.Add);
        opens.Should().Be(1);
        late.Should().Equal([1]);

        first.Dispose();
        live.OnNext(2);
        late.Should().Equal([1, 2]);
        second.Dispose();
        live.HasObservers.Should().BeFalse("nobody reads any more");
    }

    /// <summary>After everyone has left, the next reader gets the last value and a new subscription.</summary>
    [Fact]
    public void ANewOpening_StartsWithTheLastValue_AndFollowsTheSource()
    {
        var live = new Subject<int>();
        var shared = live.ShareLatest();
        var first = shared.Subscribe(_ => { });
        live.OnNext(1);
        first.Dispose();

        var seen = new List<int>();
        using var second = shared.Subscribe(seen.Add);
        live.OnNext(2);

        seen.Should().Equal([1, 2]);
    }

    /// <summary>A source that ended is not asked again; dropping the shared stream is the cache's job.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnEndedSource_IsNotAskedAgain(bool fails)
    {
        var opens = 0;
        var shared = Observable.Defer(() =>
        {
            opens++;
            return fails
                ? Observable.Return(1).Concat(Observable.Throw<int>(new TimeoutException()))
                : Observable.Return(1);
        }).ShareLatest();
        shared.Subscribe(_ => { }, _ => { }).Dispose();

        var seen = new List<int>();
        Exception? fault = null;
        var completed = false;
        using var late = shared.Subscribe(seen.Add, ex => fault = ex, () => completed = true);

        opens.Should().Be(1);
        seen.Should().Equal([1]);
        (fault is TimeoutException).Should().Be(fails);
        completed.Should().Be(!fails);
    }

    /// <summary>A reader that arrives while the source is being released opens it anew.</summary>
    [Fact]
    public void AReaderThatArrivesDuringTheRelease_HasASource()
    {
        var live = new Subject<int>();
        var seen = new List<int>();
        IDisposable? second = null;
        IObservable<int> shared = Observable.Empty<int>();
        shared = Observable.Create<int>(observer =>
        {
            var upstream = live.Subscribe(observer);
            return Disposable.Create(() =>
            {
                upstream.Dispose();
                second ??= shared.Subscribe(seen.Add);
            });
        }).ShareLatest();

        shared.Subscribe(_ => { }).Dispose();
        live.OnNext(2);

        seen.Should().Equal([2]);
        second?.Dispose();
        live.HasObservers.Should().BeFalse();
    }

    /// <summary>
    /// While the source is still subscribing, or still being released, other readers come and go freely.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASlowSource_HoldsUpNobodyElse(bool slowToSubscribe)
    {
        var ct = TestContext.Current.CancellationToken;
        using var inTheSlowPart = new AsyncSubject<Unit>();
        using var otherIsDone = new AsyncSubject<Unit>();
        var slowParts = 0;
        var goOn = 0;
        void Slow()
        {
            if (Interlocked.Increment(ref slowParts) > 1)
                return;
            inTheSlowPart.OnNext(Unit.Default);
            inTheSlowPart.OnCompleted();
            SpinWait.SpinUntil(() => Volatile.Read(ref goOn) == 1, TestTimeouts.Convergence);
        }
        var shared = Observable.Create<int>(_ =>
        {
            if (slowToSubscribe)
                Slow();
            return slowToSubscribe ? Disposable.Empty : Disposable.Create(Slow);
        }).ShareLatest();

        var first = Task.Factory.StartNew(() => shared.Subscribe(_ => { }).Dispose(), ct,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task other = Task.CompletedTask;
        try
        {
            await inTheSlowPart.Should().Within(TestTimeouts.Convergence).Emit("the source is in its slow part", ct);
            other = Task.Factory.StartNew(() =>
            {
                shared.Subscribe(_ => { }).Dispose();
                otherIsDone.OnNext(Unit.Default);
                otherIsDone.OnCompleted();
            }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            // Half the time the slow part takes at most, so this can only pass while it is still slow.
            await otherIsDone.Should().Within(TestTimeouts.Convergence / 2)
                .Emit("the other reader comes and goes while the source is slow", ct);
        }
        finally
        {
            Volatile.Write(ref goOn, 1);
            await Task.WhenAll(first, other);
        }
    }
}
