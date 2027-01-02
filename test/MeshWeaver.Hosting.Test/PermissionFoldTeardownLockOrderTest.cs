using System;
using System.Collections.Generic;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 Two queries of ONE permission fold that fail on two threads must not wait for each other.
///
/// <para>The fold is a <c>SelectMany</c> whose inner combines the subject's own permissions with a
/// second, recursive fold for the public surface. Both folds read the same shared queries, and a
/// teardown ends those queries on more than one thread: the release lane tells the subscribers that
/// are attached, and a subscriber that arrives afterwards gets the stored error inside its own
/// subscribe call. Combined with Rx <c>Zip</c>, one thread held the <c>Zip</c> gate and waited for the
/// <c>SelectMany</c> gate while the other held the <c>SelectMany</c> gate and, disposing its inners,
/// waited for the <c>Zip</c> gate. Neither returned, and a pooled query leaf that was subscribing
/// through the fold never ended.</para>
///
/// <para><b>The order is forced, not raced.</b> The failing outer query reaches the fold's subscriber
/// while the <c>SelectMany</c> gate is held and before the inners are disposed. From exactly there the
/// test fails the public leg's query on a second thread and waits until that thread is blocked; only
/// then does the first thread go on to dispose the inners.</para>
///
/// <para><b>Negative control:</b> with <c>Zip</c> in <c>PermissionEvaluator</c> in place of
/// <c>WhenBoth</c> both joins below run out.</para>
/// </summary>
public class PermissionFoldTeardownLockOrderTest(ITestOutputHelper output) : HubTestBase(output)
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    /// <summary>The fold's own failure and the public leg's failure, one thread each, both end.</summary>
    [Fact(Timeout = 120_000)]
    public void TwoQueriesOfOneFoldFailingOnTwoThreads_BothReturn()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var cache = new HandDrivenMemberships();
        var hub = Mesh.GetHostedHub(new Address("foldmesh", "1"), c => c
            .AddData()
            .WithPostingIdentity(PostingIdentity.System)
            .WithServices(services => services.AddSingleton<IMeshNodeStreamCache>(cache)));

        Exception? received = null;
        var publicLegBlocked = false;
        Thread? publicLeg = null;

        // NOT `using`: on a regression both threads below hold a gate this disposal needs.
        var subscription = PermissionEvaluator.GetEffectivePermissions(hub, "Space/Node", "user-1")
            .Subscribe(_ => { }, error =>
            {
                received = error;
                // Here the SelectMany gate is held by this thread and its inners are still subscribed.
                publicLeg = Start(() => cache.Fail(1));
                publicLegBlocked = IsBlocked(publicLeg);
            });
        cache.Subscribers.Should().Be(2,
            "CONTROL: the fold reads the memberships once for the subject and once for the public leg");
        received.Should().BeNull("CONTROL: nothing has failed yet");

        var outer = Start(() => cache.Fail(0));
        var outerReturned = outer.Join(Bound);

        publicLegBlocked.Should().BeTrue(
            "CONTROL: the public leg's failure must be inside the fold, waiting for the gate the first "
            + "thread holds — otherwise the two never met and this test proves nothing");
        outerReturned.Should().BeTrue(
            "disposing the fold's inners must not need a gate that the public leg's failure is holding");
        publicLeg!.Join(Bound).Should().BeTrue("the second failure ends once the first one has let go");
        received.Should().BeOfType<InvalidOperationException>();
        subscription.Dispose();
    }

    private static Thread Start(Action body)
    {
        var thread = new Thread(() => body()) { IsBackground = true };
        thread.Start();
        return thread;
    }

    /// <summary>
    /// True once <paramref name="thread"/> has been waiting for 20 samples in a row: a single sample
    /// could catch a short wait inside the runtime on the way to the gate.
    /// </summary>
    private static bool IsBlocked(Thread thread)
    {
        var inARow = 0;
        return SpinWait.SpinUntil(() =>
        {
            Thread.Sleep(5);
            inARow = (thread.ThreadState & ThreadState.WaitSleepJoin) != 0 ? inARow + 1 : 0;
            return inARow >= 20 || !thread.IsAlive;
        }, Bound) && thread.IsAlive;
    }

    /// <summary>
    /// Answers every security query with "no rows" at once, except the memberships read: its first
    /// subscriber (the subject's fold) gets the rows, its second (the public leg) is left waiting, and
    /// the test fails either of them by hand.
    /// </summary>
    private sealed class HandDrivenMemberships : IMeshNodeStreamCache
    {
        private readonly List<IObserver<IEnumerable<MeshNode>>> observers = [];

        public int Subscribers => observers.Count;

        public void Fail(int subscriber)
            => observers[subscriber].OnError(new InvalidOperationException($"query of subscriber {subscriber} ended"));

        public IObservable<IEnumerable<MeshNode>> GetQuery(object id, JsonSerializerOptions options, params string[] queries)
            => !Equals(id, SecurityQueries.MembershipsQueryId)
                ? Observable.Return<IEnumerable<MeshNode>>([]).Concat(Observable.Never<IEnumerable<MeshNode>>())
                : Observable.Create<IEnumerable<MeshNode>>(observer =>
                {
                    observers.Add(observer);
                    if (observers.Count == 1)
                        observer.OnNext([]);
                    return Disposable.Empty;
                });

        public IObservable<IEnumerable<MeshNode>>? GetQuery(object id) => null;
        public IObservable<MeshNode> GetStream(string path, JsonSerializerOptions options) => Observable.Never<MeshNode>();
        public IObservable<MeshNode> Update(string path, Func<MeshNode, MeshNode> update, JsonSerializerOptions options)
            => Observable.Never<MeshNode>();
        public IObservable<MeshNode> Overwrite(string path, MeshNode node, JsonSerializerOptions options)
            => Observable.Never<MeshNode>();
        public void Invalidate(string path) { }
        public bool ReleaseIfUnwatched(string path) => false;
    }
}
