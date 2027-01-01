using System.Collections.Concurrent;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// A pending "when this person signs up" subscription is looked up once, not again on every write to the
/// list of subscriptions (a repeating timer writes its next slot into that list each time it fires) — and
/// a sign-up is never missed for it.
/// </summary>
public class EventSubscriptionLookupOnceTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Space = "LookupSpace";
    private const string Lookup = EventSubscriptionRunner.LookupPurpose;

    private sealed class SilentChangeFeed : IMeshChangeFeed
    {
        public void Publish(MeshChangeEvent change) { }
        public IDisposable Subscribe(Action<MeshChangeEvent> handler, MeshChangeKind? filter = null)
            => System.Reactive.Disposables.Disposable.Empty;
    }

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => ConfigureMeshBase(builder)
            .AddMeshNodes(new MeshNode(Space) { Name = "Lookup Space", NodeType = "Space" });

    private IMeshService MeshService => Mesh.ServiceProvider.GetRequiredService<IMeshService>();
    private AccessService Access => Mesh.ServiceProvider.GetRequiredService<AccessService>();

    private static EventSubscription SignUp(string id, string email) => new()
    {
        Id = id,
        TriggerType = EventTriggerType.NodeChange,
        TriggerNodeType = "User",
        TriggerKind = MeshChangeKind.Created,
        MatchField = "email",
        MatchValue = email,
        ContinuationType = EventContinuationType.GrantSpaceAccess,
        TargetPath = Space,
        Role = "Editor",
    };

    private static EventSubscription HourlyTimer(int slot) => new()
    {
        Id = "hourly",
        TriggerType = EventTriggerType.Timer,
        FireAt = DateTimeOffset.UtcNow.AddHours(5 + slot),
        RepeatEvery = TimeSpan.FromHours(1),
        ContinuationType = EventContinuationType.RunScript,
        TargetPath = "Nobody/Script",
    };

    private static MeshNode[] Nodes(params IEnumerable<EventSubscription> subscriptions) =>
        [.. subscriptions.Select(s => new MeshNode(s.Id, EventSubscriptionNodeType.Namespace)
        {
            NodeType = EventSubscriptionNodeType.NodeType,
            Content = s,
        })];

    private static QueryResultChange<MeshNode> Nobody(params string[] silent) => new()
    {
        ChangeType = QueryChangeType.Initial,
        Items = [],
        SilentProviders = silent,
    };

    /// <summary>A runner whose list of subscriptions is <paramref name="list"/> and whose lookups are counted
    /// and answered by <paramref name="answer"/>.</summary>
    private EventSubscriptionRunner Runner(
        ISubject<IEnumerable<MeshNode>> list, ConcurrentQueue<string> lookups,
        Func<int, IObservable<QueryResultChange<MeshNode>>>? answer = null,
        IObservable<QueryResultChange<MeshNode>>? watch = null)
        => new(Mesh, new SilentChangeFeed(), MeshService, Access)
        {
            OpenQueryOverride = (id, _) => id == "event-subscriptions" ? list : Observable.Never<IEnumerable<MeshNode>>(),
            OpenMeshQueryOverride = (purpose, query) =>
            {
                if (purpose != Lookup)
                    return watch ?? Observable.Never<QueryResultChange<MeshNode>>();
                lookups.Enqueue(query);
                return answer?.Invoke(lookups.Count) ?? Observable.Return(Nobody());
            },
        };

    [Fact(Timeout = 60000)]
    public async Task AnUnrelatedWriteToTheList_LooksNobodyUpAgain()
    {
        var list = new Subject<IEnumerable<MeshNode>>();
        var lookups = new ConcurrentQueue<string>();
        using var runner = Runner(list, lookups);
        await runner.StartAsync(TestContext.Current.CancellationToken);
        var waiting = Enumerable.Range(0, 20).Select(i => SignUp($"s{i}", $"person{i}@example.com")).ToArray();

        list.OnNext(Nodes([.. waiting, HourlyTimer(0)]));
        lookups.Should().HaveCount(20, "each subscription is looked up when it is first seen");

        for (var slot = 1; slot <= 3; slot++)
            list.OnNext(Nodes([.. waiting, HourlyTimer(slot)]));
        lookups.Should().HaveCount(20, "a timer recording its next slot changes none of them");

        list.OnNext(Nodes([.. waiting, SignUp("late", "late@example.com"), HourlyTimer(4)]));
        lookups.Should().HaveCount(21, "only the new subscription is looked up");
    }

    [Fact(Timeout = 60000)]
    public async Task AnEditedAddress_AndARemovedAndReAddedSubscription_AreLookedUpAgain()
    {
        var list = new Subject<IEnumerable<MeshNode>>();
        var lookups = new ConcurrentQueue<string>();
        using var runner = Runner(list, lookups);
        await runner.StartAsync(TestContext.Current.CancellationToken);

        list.OnNext(Nodes(SignUp("s", "first@example.com")));
        list.OnNext(Nodes(SignUp("s", "second@example.com")));
        lookups.Should().HaveCount(2);
        lookups.Last().Should().Contain("second@example.com");

        list.OnNext(Nodes());
        list.OnNext(Nodes(SignUp("s", "second@example.com")));
        lookups.Should().HaveCount(3, "a subscription that left and came back starts over");
    }

    [Theory(Timeout = 60000)]
    [InlineData("failed")]
    [InlineData("silent provider")]
    [InlineData("no answer")]
    public async Task ALookupWithoutACompleteAnswer_IsRepeatedByTheNextEmission(string outcome)
    {
        var list = new Subject<IEnumerable<MeshNode>>();
        var lookups = new ConcurrentQueue<string>();
        using var runner = Runner(list, lookups, n => n > 1
            ? Observable.Return(Nobody())
            : outcome switch
            {
                "failed" => Observable.Throw<QueryResultChange<MeshNode>>(new TimeoutException("store")),
                "silent provider" => Observable.Return(Nobody("store")),
                _ => Observable.Empty<QueryResultChange<MeshNode>>(),
            });
        await runner.StartAsync(TestContext.Current.CancellationToken);

        for (var i = 0; i < 3; i++)
            list.OnNext(Nodes(SignUp("s", "someone@example.com")));

        lookups.Should().HaveCount(2, "the first gave no complete answer, the second did");
    }

    [Fact(Timeout = 60000)]
    public async Task ALostWatch_MakesTheNextEmissionLookAgain()
    {
        var list = new Subject<IEnumerable<MeshNode>>();
        var lookups = new ConcurrentQueue<string>();
        var watch = new Subject<QueryResultChange<MeshNode>>();
        using var runner = Runner(list, lookups,
            watch: Observable.Defer(() => watch.HasObservers || lookups.Count > 1
                ? Observable.Never<QueryResultChange<MeshNode>>()
                : watch));
        await runner.StartAsync(TestContext.Current.CancellationToken);

        list.OnNext(Nodes(SignUp("s", "someone@example.com")));
        watch.OnError(new TimeoutException("watch lost"));
        list.OnNext(Nodes(SignUp("s", "someone@example.com")));
        list.OnNext(Nodes(SignUp("s", "someone@example.com")));

        lookups.Should().HaveCount(2, "someone may have signed up while nobody was watching");
    }

    /// <summary>An ordinary address never was free text, quoted or not; a value with a space in it was.</summary>
    [Theory]
    [InlineData("someone@example.com", false)]
    [InlineData("some.one+tag@example.com", false)]
    [InlineData("o'brien@example.com", false)]
    [InlineData("Some One <someone@example.com>", true)]
    public void TheLookupQuery_IsNeverFreeText(string value, bool bareWasFreeText)
    {
        var bare = new QueryParser().Parse($"nodeType:User partitions:all content.email:{value}");
        string.IsNullOrEmpty(bare.TextSearch).Should().Be(!bareWasFreeText);

        var query = EventSubscriptionRunner.LookupQuery(SignUp("s", value));
        var parsed = new QueryParser().Parse(query);
        parsed.TextSearch.Should().BeNullOrEmpty();
        parsed.CrossPartition.Should().BeTrue();
        query.Should().Contain(value);
    }

    // ── on the real store: nobody is missed ─────────────────────────────────────────────────────────

    private async Task SignsUp(string id, string email)
    {
        using (Access.ImpersonateAsSystem())
            await MeshService.CreateNode(new MeshNode(id)
            {
                NodeType = "User",
                Name = id,
                Content = new User { Email = email, FullName = id },
            }).Should().Emit(cancellationToken: TestContext.Current.CancellationToken);
    }

    private async Task Write(EventSubscription subscription)
        => await EventSubscriptionOps.CreateSubscription(MeshService, subscription)
            .Should().Emit(cancellationToken: TestContext.Current.CancellationToken);

    private async Task Fires(string id)
    {
        var final = await Mesh.GetWorkspace().GetMeshNodeStream(EventSubscriptionNodeType.Path(id))
            .Select(n => n?.ContentAs<EventSubscription>(Mesh.JsonSerializerOptions))
            .Where(s => s is not null and not { Status: EventSubscriptionStatus.Pending })
            .FirstAsync().Timeout(40.Seconds()).Await();
        Assert.True(final!.Status == EventSubscriptionStatus.Fired, $"ended {final.Status}: {final.LastError}");
    }

    /// <summary>The real store, with the trigger-node watch off so only the lookup can find the person, and
    /// the first <paramref name="failures"/> lookups failing.</summary>
    private (EventSubscriptionRunner Runner, ConcurrentQueue<string> Lookups) LookupOnlyRunner(int failures = 0)
    {
        var lookups = new ConcurrentQueue<string>();
        return (new EventSubscriptionRunner(Mesh, new SilentChangeFeed(), MeshService, Access)
        {
            OpenMeshQueryOverride = (purpose, query) =>
            {
                if (purpose != Lookup)
                    return Observable.Never<QueryResultChange<MeshNode>>();
                lookups.Enqueue(query);
                return lookups.Count <= failures
                    ? Observable.Throw<QueryResultChange<MeshNode>>(new TimeoutException("store"))
                    : MeshService.Query<MeshNode>(MeshQueryRequest.FromQuery(query));
            },
        }, lookups);
    }

    private static async Task Until(Func<bool> condition)
        => await Observable.Interval(50.Milliseconds()).StartWith(0L)
            .Where(_ => condition()).FirstAsync().Timeout(20.Seconds()).Await();

    [Fact(Timeout = 60000)]
    public async Task SomeoneWhoSignedUpWhileTheRunnerWasDown_IsFoundAtStart()
    {
        await Write(SignUp("down", "down@example.com"));
        await SignsUp("downperson", "down@example.com");
        var (runner, _) = LookupOnlyRunner();
        using (runner)
        {
            await runner.StartAsync(TestContext.Current.CancellationToken);
            await Fires("down");
        }
    }

    [Fact(Timeout = 60000)]
    public async Task SomeoneWhoSignedUpBeforeTheSubscriptionWasWritten_OrEditedToTheirAddress_IsFound()
    {
        await SignsUp("earlyperson", "early@example.com");
        await SignsUp("otherperson", "other@example.com");
        var (runner, lookups) = LookupOnlyRunner();
        using (runner)
        {
            await runner.StartAsync(TestContext.Current.CancellationToken);
            await Write(SignUp("early", "early@example.com"));
            await Fires("early");

            await Write(SignUp("edited", "nobody@example.com"));
            await Until(() => lookups.Any(q => q.Contains("nobody@example.com")));
            await Write(SignUp("edited", "other@example.com"));
            await Fires("edited");
        }
    }

    [Fact(Timeout = 60000)]
    public async Task AFailedLookup_IsRepeated_AndFindsThePerson()
    {
        await SignsUp("retryperson", "retry@example.com");
        var (runner, lookups) = LookupOnlyRunner(failures: 1);
        using (runner)
        {
            await runner.StartAsync(TestContext.Current.CancellationToken);
            await Write(SignUp("retry", "retry@example.com"));
            await Until(() => !lookups.IsEmpty);
            await Write(HourlyTimer(0));
            await Fires("retry");
        }
    }

    [Fact(Timeout = 60000)]
    public async Task SomeoneWhoSignsUpAfterTheLookup_IsFoundByTheWatch()
    {
        var lookups = new ConcurrentQueue<string>();
        using var runner = new EventSubscriptionRunner(Mesh, new SilentChangeFeed(), MeshService, Access)
        {
            OpenMeshQueryOverride = (purpose, query) =>
            {
                if (purpose == Lookup)
                    lookups.Enqueue(query);
                return MeshService.Query<MeshNode>(MeshQueryRequest.FromQuery(query));
            },
        };
        await runner.StartAsync(TestContext.Current.CancellationToken);
        await Write(SignUp("after", "after@example.com"));
        await Until(() => !lookups.IsEmpty);
        await Write(HourlyTimer(0));
        await Until(() => runner.PendingSnapshot.Count == 2);

        await SignsUp("afterperson", "after@example.com");
        await Fires("after");
        lookups.Should().ContainSingle("the person was found without a second lookup");
    }
}
