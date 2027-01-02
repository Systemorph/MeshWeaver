using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reactive.Threading.Tasks;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Hosting.Persistence;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Testing.FaultInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// MeshWeaver#9206 — what two saves of ONE node owe each other when the first one is applied by its
/// owner but its storage write is slow, fails, or dies with the owner: no save is answered as stored
/// before it is, the later save stays the last word, and nothing is lost.
/// </summary>
public class ASaveQueuedBehindASlowSaveTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    /// <summary>Longer than the 5 s after which the queue goes on without the first save's answer.</summary>
    private static readonly TimeSpan PastTheQueueBound = TimeSpan.FromSeconds(7);

    /// <summary>A save answers within 31 s, also one that waits for another; the rest is scheduling.</summary>
    private static readonly TimeSpan TodaysLimit = TimeSpan.FromSeconds(35);

    private const string Circular = "two saves wait for each other; the bound is what ends them, and that is the subject";

    private readonly ConcurrentDictionary<string, HeldFlush> _held = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The first storage write of one path; when and how it ends is the test's choice.</summary>
    private sealed class HeldFlush
    {
        private int _taken;
        /// <summary>Holds every storage write of the path, not only the first.</summary>
        public volatile bool All;
        public readonly AsyncSubject<Unit> Reached = new();
        public readonly AsyncSubject<Exception?> Outcome = new();
        public bool Take() => Interlocked.Exchange(ref _taken, 1) == 0 || All;
        public void End(Exception? error = null) { Outcome.OnNext(error); Outcome.OnCompleted(); }
    }

    private sealed class HoldingFlush(IMessageHub hub, ConcurrentDictionary<string, HeldFlush> held) : IPostCommitFlush
    {
        private readonly StoragePostCommitFlush _inner = new(hub);

        public IObservable<bool> Flush(object committed)
        {
            if (committed is not MeshNode node || !held.TryGetValue(node.Path, out var hold) || !hold.Take())
                return _inner.Flush(committed);
            var registry = hub.ServiceProvider.GetRequiredService<PostCommitFlushRegistry>();
            registry.Claim(node.Path, node.Version);
            hold.Reached.OnNext(Unit.Default);
            hold.Reached.OnCompleted();
            return hold.Outcome.SelectMany(error =>
                {
                    if (error is null)
                        return _inner.Flush(node);
                    // As the production flush: the refusal is noted, the claim is given back.
                    registry.NoteRefused(node.Path, node.Version);
                    return Observable.Throw<bool>(error);
                })
                .Finally(() => registry.Release(node.Path, node.Version));
        }

        public bool WasRefused(object live) => _inner.WasRefused(live);
        public IObservable<bool>? PendingFlush(object live) => _inner.PendingFlush(live);
        public void PublishUpdated(object committed) => _inner.PublishUpdated(committed);
    }

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder.ConfigureServices(services =>
        {
            services.AddSingleton<IPostCommitFlush>(sp => new HoldingFlush(sp.GetRequiredService<IMessageHub>(), _held));
            return services;
        })).AddFaultInjectingStorageOverTheChain();

    /// <summary>A stored node whose next storage write is held: just created, or saved once since.</summary>
    private async Task<(string Path, HeldFlush Flush)> NewNode(CancellationToken ct, bool savedOnce = true)
    {
        var path = $"{TestPartition}/save-{Guid.NewGuid().ToString("N")[..8]}";
        await NodeFactory.CreateNode(MeshNode.FromPath(path) with
        {
            Name = "start", NodeType = "Markdown", State = MeshNodeState.Active,
        }).Should().Within(TestTimeouts.Convergence).Emit("the node", ct);
        if (savedOnce)
            (await Save(path, n => n with { Category = "warm" })).Kind.Should().Be(NotificationKind.OnNext, "CONTROL: saves work");
        return (path, _held[path] = new HeldFlush());
    }

    /// <summary>The first value of a signal that ends; a fault after that is written to the output.</summary>
    private async Task<T> Answer<T>(IObservable<T> signal, CancellationToken ct = default) =>
        (await signal.Take(1).ObserveCompletion(ex => Output.WriteLine($"late fault: {ex.Message}"), ct))!;

    private Task<Notification<MeshNode>> Save(string path, Func<MeshNode, MeshNode> change, bool allOrNothing = false) =>
        Answer(Mesh.ServiceProvider.GetRequiredService<AccessService>()
            .RunAsSystem(() => Mesh.GetWorkspace().GetMeshNodeStream(path) is var node && allOrNothing
                ? node.UpdateAtomic(change)
                : node.Update(change))
            .Take(1).Materialize());

    private static Func<MeshNode, MeshNode> Name(string name) => n => n with { Name = name };

    private Task<MeshNode?> Stored(string path) =>
        Answer(Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>().Read(path, Mesh.JsonSerializerOptions));

    private Task<MeshNode?> Owned(string path) => Answer(Mesh.ServiceProvider.GetRequiredService<AccessService>()
        .RunAsSystem(() => Mesh.GetMeshNode(path)));

    private Task Reached(HeldFlush flush, CancellationToken ct) => Answer(flush.Reached, ct).WaitAsync(TestTimeouts.Convergence, ct);

    private Task<bool> AnsweredWithin(Task save, TimeSpan window, CancellationToken ct)
        => Answer(save.ToObservable().Select(_ => true).Merge(Observable.Timer(window).Select(_ => false)), ct);

    private static void ShouldNotBeRepeated(Notification<MeshNode> answer)
    {
        answer.Kind.Should().Be(NotificationKind.OnError, "the overtaken save is not repeated");
        answer.Exception!.Message.Should().Contain("was not repeated", "and says so");
    }

    /// <summary>Owner and store both settle on <paramref name="name"/>, and still hold it after any repeat had its time.</summary>
    private async Task ShouldEndAs(string path, string name, CancellationToken ct)
    {
        await Observable.Timer(TimeSpan.Zero, TimeSpan.FromMilliseconds(100))
            .Select(_ => Observable.FromAsync(() => Stored(path))).Concat()
            .Should().Within(TestTimeouts.Convergence).Match(n => n?.Name == name, "the store gets there", ct);
        await Task.Delay(TimeSpan.FromSeconds(1), ct);
        (await Owned(path))!.Name.Should().Be(name, "at the owner");
        (await Stored(path))!.Name.Should().Be(name, "in the store");
    }

    /// <summary>The store refuses the first save: its owner keeps the applied state, does not take it back.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ARefusedSave_IsReported_AndTheOwnerKeepsTheAppliedState()
    {
        var ct = TestContext.Current.CancellationToken;
        var (path, flush) = await NewNode(ct);
        var first = Save(path, Name("first"));
        await Reached(flush, ct);
        (await AnsweredWithin(first, TimeSpan.FromSeconds(1), ct)).Should().BeFalse("it is not stored yet");
        (await Owned(path))!.Name.Should().Be("first", "the owner applied it");
        (await Stored(path))!.Name.Should().Be("start", "CONTROL: the store holds nothing of it");
        flush.End(new InvalidOperationException("the store refused the write"));
        (await first).Kind.Should().Be(NotificationKind.OnError, "the store refused it");
        (await Owned(path))!.Name.Should().Be("first", "the owner does not take the applied state back");
        (await Save(path, n => n with { Category = "second" })).Kind.Should().Be(NotificationKind.OnNext);
        await ShouldEndAs(path, "first", ct);
        (await Stored(path))!.Category.Should().Be("second", "the next save stores the whole node");
    }

    /// <summary>The same change asked for twice: the second answer waits for the first one's storage write,
    /// also when the owner has answered the first save before that write was done.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheSameSaveAgain_IsNotCalledStored_BeforeItIs(bool theFirstIsAnsweredEarly)
    {
        var ct = TestContext.Current.CancellationToken;
        var (path, flush) = await NewNode(ct);
        var first = Save(path, Name("first"));
        var again = Save(path, Name("first"));
        await Reached(flush, ct);
        if (theFirstIsAnsweredEarly)
            // The owner answers after 10 s although its storage write is still running.
            (await first.WaitAsync(TodaysLimit, ct)).Kind.Should().Be(NotificationKind.OnNext, "CONTROL: applied, answered early");
        (await AnsweredWithin(again, theFirstIsAnsweredEarly ? TimeSpan.FromSeconds(2) : PastTheQueueBound, ct))
            .Should().BeFalse("the store does not hold what it asks for");
        (await Stored(path))!.Name.Should().Be("start", "CONTROL: nothing is stored");
        flush.End(new InvalidOperationException("the store refused the write"));
        await first.WaitAsync(TodaysLimit, ct);
        (await again.WaitAsync(TodaysLimit, ct)).Kind.Should().Be(NotificationKind.OnNext, "it is then saved on its own");
        (await Stored(path))!.Name.Should().Be("first", "a save answered as stored is stored");
    }

    /// <summary>The same question put to the owner by another writer.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheOwnerAnswersAPatchThatChangesNothing_WithTheRunningStorageWrite(bool stored)
    {
        var ct = TestContext.Current.CancellationToken;
        var (path, flush) = await NewNode(ct);
        var first = Save(path, Name("first"));
        await Reached(flush, ct);
        var patch = Answer(Mesh.ServiceProvider.GetRequiredService<AccessService>()
            .RunAsSystem(() => GetClient().Observe<PatchDataResponse>(
                new PatchDataRequest(new MeshNodeReference(), new RawJson("{\"name\":\"first\"}")),
                o => o.WithTarget(new Address(path)))), ct);
        (await AnsweredWithin(patch, TimeSpan.FromSeconds(2), ct)).Should().BeFalse("the storage write still runs");
        flush.End(stored ? null : new InvalidOperationException("the store refused the write"));
        (await patch.WaitAsync(TodaysLimit, ct)).Message.Success.Should().Be(stored);
        await first.WaitAsync(TodaysLimit, ct);
    }

    /// <summary>
    /// The first save's storage write ends with the owner's teardown after the second save was applied; its
    /// writer would repeat it. The later save stays the last word — also when it only puts the old value
    /// back, which no comparison of values can see.
    /// </summary>
    [Theory(Timeout = 120_000)]
    [InlineData(false, "second")]
    [InlineData(true, "second")]
    [InlineData(false, "start")]
    [InlineData(true, "start")]
    public async Task TheLaterSave_StaysTheLastWord_WhenTheFirstWouldBeRepeated(bool recycleTheOwner, string later)
    {
        var ct = TestContext.Current.CancellationToken;
        var (path, flush) = await NewNode(ct);
        var first = Save(path, Name("first"));
        var second = Save(path, Name(later));
        await Reached(flush, ct);
        (await second.WaitAsync(TodaysLimit, ct)).Kind.Should().Be(NotificationKind.OnNext, "CONTROL: the queue went on");
        first.IsCompleted.Should().BeFalse("CONTROL: the first save has no answer yet");
        if (recycleTheOwner)
            Mesh.GetHostedHub(new Address(path), HostedHubCreation.Never)!.Dispose();
        else
            flush.End(new ObjectDisposedException("owner"));
        ShouldNotBeRepeated(await first.WaitAsync(TodaysLimit, ct));
        await ShouldEndAs(path, later, ct);
    }

    /// <summary>An overtaken save whose change is still in place is a success: nothing of it is missing.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AnOvertakenSave_WhoseChangeStands_IsASuccess()
    {
        var ct = TestContext.Current.CancellationToken;
        var (path, flush) = await NewNode(ct);
        var first = Save(path, Name("first"));
        var second = Save(path, n => n with { Category = "second" });
        await Reached(flush, ct);
        (await second.WaitAsync(TodaysLimit, ct)).Kind.Should().Be(NotificationKind.OnNext, "CONTROL: the queue went on");
        flush.End(new ObjectDisposedException("owner"));
        (await first.WaitAsync(TodaysLimit, ct)).Kind.Should().Be(NotificationKind.OnNext);
        await ShouldEndAs(path, "first", ct);
        (await Stored(path))!.Category.Should().Be("second");
    }

    /// <summary>The first save's storage write runs only after the second save: the older state may not replace the newer row.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AnOlderStorageWriteThatRunsLate_DoesNotReplaceTheNewerRow()
    {
        var ct = TestContext.Current.CancellationToken;
        var (path, flush) = await NewNode(ct);
        var first = Save(path, Name("first"));
        var second = Save(path, Name("second"));
        await Reached(flush, ct);
        (await second.WaitAsync(TodaysLimit, ct)).Kind.Should().Be(NotificationKind.OnNext, "CONTROL: the queue went on");
        flush.End();
        (await first.WaitAsync(TodaysLimit, ct)).Kind.Should().Be(NotificationKind.OnNext);
        await ShouldEndAs(path, "second", ct);
    }

    /// <summary>Storing the first save waits for a second save of the same node, which waits for the first: both end.</summary>
    [ExpectsTimeoutTerminal(TimeoutTerminalKinds.WriteVerdict, Circular)]
    [Fact(Timeout = 120_000)]
    public async Task ASaveIssuedWhileAnotherIsHandled_Ends()
    {
        var ct = TestContext.Current.CancellationToken;
        var (path, flush) = await NewNode(ct);
        var clock = Stopwatch.StartNew();
        var first = Save(path, Name("first"));
        await Reached(flush, ct);
        var inside = Save(path, Name("first"));
        _ = inside.ContinueWith(_ => flush.End(), TaskScheduler.Default);
        await Task.WhenAll(first, inside).WaitAsync(TodaysLimit, ct);
        Output.WriteLine($"both ended after {clock.Elapsed.TotalSeconds:0.0} s: {(await first).Kind}, {(await inside).Kind}");
        clock.Elapsed.Should().BeLessThan(TodaysLimit);
        (await inside).Kind.Should().Be(NotificationKind.OnError, "it relied on a save that was not stored yet");
        await ShouldEndAs(path, "first", ct);
    }

    /// <summary>Two nodes whose saves wait for each other: every save ends.</summary>
    [ExpectsTimeoutTerminal(TimeoutTerminalKinds.WriteVerdict, Circular)]
    [Fact(Timeout = 120_000)]
    public async Task AChainOfNodesWaitingForEachOther_Ends()
    {
        var ct = TestContext.Current.CancellationToken;
        var (a, flushA) = await NewNode(ct);
        var (b, flushB) = await NewNode(ct);
        var clock = Stopwatch.StartNew();
        var firstA = Save(a, Name("first"));
        var firstB = Save(b, Name("first"));
        await Reached(flushA, ct);
        await Reached(flushB, ct);
        var againA = Save(a, Name("first"));
        var againB = Save(b, Name("first"));
        _ = againB.ContinueWith(_ => flushA.End(), TaskScheduler.Default);
        _ = againA.ContinueWith(_ => flushB.End(), TaskScheduler.Default);
        await Task.WhenAll(firstA, firstB, againA, againB).WaitAsync(TodaysLimit, ct);
        Output.WriteLine($"all ended after {clock.Elapsed.TotalSeconds:0.0} s");
        clock.Elapsed.Should().BeLessThan(TodaysLimit);
        await ShouldEndAs(a, "first", ct);
        await ShouldEndAs(b, "first", ct);
    }

    /// <summary>The owner goes away; the store takes nothing it writes on its way out.</summary>
    private async Task EndTheOwner(string path, CancellationToken ct)
    {
        using var refused = StoreRefuses(path);
        await EndTheOwnerOnly(path, ct);
    }

    private FaultSwitch StoreRefuses(string path) =>
        Mesh.ServiceProvider.GetRequiredService<FaultInjectingStorageAdapter>().RefuseWritesAsJudged(path);

    private async Task EndTheOwnerOnly(string path, CancellationToken ct)
    {
        var owner = Mesh.GetHostedHub(new Address(path), HostedHubCreation.Never)!;
        owner.Dispose();
        await Answer(owner.DisposalCompleted, ct).WaitAsync(TestTimeouts.Convergence, ct);
    }

    /// <summary>One write as the queue starts it, with a place in the order that the test chooses.</summary>
    private Task<Notification<MeshNode>> SaveInOrder(string path, QueuedWriteOrder order,
        Func<MeshNode, MeshNode> change, MeshNode? handedBase = null, bool allOrNothing = false) =>
        Answer(Mesh.ServiceProvider.GetRequiredService<AccessService>()
            .RunAsSystem(() => new MeshNodeStreamHandle(Mesh.GetWorkspace(), path, cache: null, bypassCache: true)
                .UpdateQueued(change, handedBase, allOrNothing: allOrNothing, order: order))
            .Take(1).Materialize());

    /// <summary>
    /// An earlier save is refused for good and never reached the node. A save behind it that changes nothing
    /// is correct and stored: it succeeds and writes nothing, also when a later save has started.
    /// </summary>
    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASaveThatChangesNothing_Succeeds_WhenTheEarlierOneWasRefusedForGood(bool overtaken)
    {
        var ct = TestContext.Current.CancellationToken;
        var (path, _) = await NewNode(ct);
        var before = (await Owned(path))!.Version;
        var earlier = new AsyncSubject<bool>();
        var save = SaveInOrder(path, new QueuedWriteOrder(() => overtaken, earlier, DateTimeOffset.UtcNow),
            n => n with { Category = "warm" });
        (await AnsweredWithin(save, TimeSpan.FromSeconds(1), ct)).Should().BeFalse(
            "CONTROL: it waits for the earlier one");
        earlier.OnNext(false);
        earlier.OnCompleted();
        var answer = await save.WaitAsync(TodaysLimit, ct);
        answer.Kind.Should().Be(NotificationKind.OnNext, answer.Exception?.Message ?? "it is in place and stored");
        (await Owned(path))!.Version.Should().Be(before, "nothing was changed");
    }

    /// <summary>
    /// A later save has started but changed nothing, and the owner is loaded from the store again without the
    /// first save. Nothing newer was applied, so the first one is repeated: the version it was based on is the
    /// one the store holds, for a node just created as for one saved since.
    /// </summary>
    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOvertakenSave_IsRepeated_WhenNothingNewerWasApplied(bool savedOnce)
    {
        var ct = TestContext.Current.CancellationToken;
        var (path, flush) = await NewNode(ct, savedOnce);
        (await Owned(path))!.Version.Should().Be(savedOnce ? 2 : 1, "CONTROL: the owner counts from the creation");
        var first = Save(path, Name("first"));
        await Reached(flush, ct);
        var later = Save(path, n => n);
        (await AnsweredWithin(first, PastTheQueueBound, ct)).Should().BeFalse("CONTROL: the queue went on without it");
        await EndTheOwner(path, ct);
        var answer = await first.WaitAsync(TodaysLimit, ct);
        answer.Kind.Should().Be(NotificationKind.OnNext, answer.Exception?.Message ?? "nothing newer was applied");
        (await later.WaitAsync(TodaysLimit, ct)).Kind.Should().Be(NotificationKind.OnNext);
        await ShouldEndAs(path, "first", ct);
    }

    /// <summary>The version a save hands to the next one is the owner's, not the one its writer started from.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ASaveHandsOn_TheVersionTheOwnerGaveIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var (path, flush) = await NewNode(ct);
        flush.Take();
        long? committed = null;
        var answer = await SaveInOrder(path, new QueuedWriteOrder(() => false, null, DateTimeOffset.UtcNow)
        {
            Committed = version => committed = version
        }, Name("first"));
        answer.Kind.Should().Be(NotificationKind.OnNext, answer.Exception?.Message ?? "it is stored");
        committed.Should().Be((await Owned(path))!.Version);
    }

    /// <summary>A repeat names the version the owner gave to the base it was handed, whatever number that base carries.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ARepeat_NamesTheOwnersVersionOfItsBase()
    {
        var ct = TestContext.Current.CancellationToken;
        var (path, flush) = await NewNode(ct);
        var live = (await Owned(path))!;
        // A number above the mirror's makes the write take the handed base, as it does while the mirror is behind.
        var save = SaveInOrder(path, new QueuedWriteOrder(() => true, null, DateTimeOffset.UtcNow)
        {
            HandedBaseVersion = live.Version
        }, Name("first"), live with { Version = live.Version + 10 });
        await Reached(flush, ct);
        await EndTheOwner(path, ct);
        var answer = await save.WaitAsync(TodaysLimit, ct);
        answer.Kind.Should().Be(NotificationKind.OnNext, answer.Exception?.Message ?? "nothing newer was applied");
        await ShouldEndAs(path, "first", ct);
    }

    /// <summary>Saves that lost their owner together are repeated in their order: the later one waits for the earlier one.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ARepeat_WaitsForTheEarlierSave()
    {
        var ct = TestContext.Current.CancellationToken;
        var (path, flush) = await NewNode(ct);
        var earlier = new AsyncSubject<bool>();
        var save = SaveInOrder(path, new QueuedWriteOrder(() => false, earlier, DateTimeOffset.UtcNow), Name("first"));
        await Reached(flush, ct);
        flush.End(new ObjectDisposedException("owner"));
        (await AnsweredWithin(save, TimeSpan.FromSeconds(3), ct)).Should().BeFalse("the earlier save has no outcome yet");
        earlier.OnNext(true);
        earlier.OnCompleted();
        var answer = await save.WaitAsync(TodaysLimit, ct);
        answer.Kind.Should().Be(NotificationKind.OnNext, answer.Exception?.Message ?? "it is stored");
        await ShouldEndAs(path, "first", ct);
    }

    /// <summary>
    /// A line is added, its owner goes away before the line is stored, and a later line is saved before the
    /// first one is repeated. <c>UpdateAtomic</c> says that the update may be run again on newer state: both
    /// lines are there, once each. An ordinary update cannot be told from one that puts an old value back,
    /// so it is refused.
    /// </summary>
    [Theory(Timeout = 120_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOvertakenAddition_IsRunAgain_OnlyWhenItSaysSo(bool mayRunAgain)
    {
        var ct = TestContext.Current.CancellationToken;
        var path = await NewLog(ct);
        var flush = _held[path] = new HeldFlush();
        var overtaken = false;
        var earlier = new AsyncSubject<bool>();
        var first = SaveInOrder(path, new QueuedWriteOrder(() => Volatile.Read(ref overtaken), earlier, DateTimeOffset.UtcNow),
            Line("one"), allOrNothing: mayRunAgain);
        await Reached(flush, ct);
        await EndTheOwner(path, ct);
        // Written at the owner itself, as the whole log: whether the first line survived its owner is up to the
        // store's own retry, and this process may still show it. Here it is lost.
        (await Owned(path)).Should().NotBeNull("CONTROL: the owner is loaded again");
        await Answer(Mesh.ServiceProvider.GetRequiredService<AccessService>().RunAsSystem(() =>
            Mesh.GetHostedHub(new Address(path), HostedHubCreation.Never)!.GetWorkspace().GetMeshNodeStream()
                .Update(n => Line("two")(n with { Content = new ActivityLog("test") }))), ct);
        await Observable.Timer(TimeSpan.Zero, TimeSpan.FromMilliseconds(100))
            .Select(_ => Observable.FromAsync(() => StoredLines(path))).Concat()
            .Should().Within(TestTimeouts.Convergence).Match(lines => lines is ["two"],
                "CONTROL: the later line is stored, the first one went with its owner", ct);
        first.IsCompleted.Should().BeFalse("CONTROL: the first save has no answer yet");
        Volatile.Write(ref overtaken, true);
        earlier.OnNext(true);
        earlier.OnCompleted();
        var answer = await first.WaitAsync(TodaysLimit, ct);
        if (mayRunAgain)
            answer.Kind.Should().Be(NotificationKind.OnNext, answer.Exception?.Message ?? "it is run again");
        else
            ShouldNotBeRepeated(answer);
        (await StoredLines(path)).Should().Equal(mayRunAgain ? ["two", "one"] : new[] { "two" });
    }

    /// <summary>The same through the queue: the later line is saved while the first one has no answer, and the
    /// first one is repeated after it. Both are there once, and the first writer is told "saved".</summary>
    [Fact(Timeout = 120_000)]
    public async Task TwoAdditionsThatMayRunAgain_AreBothSaved_WhenTheFirstIsRepeated()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = await NewLog(ct);
        var flush = _held[path] = new HeldFlush();
        var first = Save(path, Line("one"), allOrNothing: true);
        var second = Save(path, Line("two"), allOrNothing: true);
        await Reached(flush, ct);
        (await second.WaitAsync(TodaysLimit, ct)).Kind.Should().Be(NotificationKind.OnNext, "CONTROL: the queue went on");
        first.IsCompleted.Should().BeFalse("CONTROL: the first save has no answer yet");
        flush.End(new ObjectDisposedException("owner"));
        var answer = await first.WaitAsync(TodaysLimit, ct);
        answer.Kind.Should().Be(NotificationKind.OnNext, answer.Exception?.Message ?? "its line is there");
        (await StoredLines(path)).Should().Equal("one", "two");
    }

    private async Task<string> NewLog(CancellationToken ct)
    {
        var path = $"{TestPartition}/log-{Guid.NewGuid().ToString("N")[..8]}";
        await NodeFactory.CreateNode(MeshNode.FromPath(path) with
        {
            Name = "log", NodeType = "Markdown", State = MeshNodeState.Active, Content = new ActivityLog("test"),
        }).Should().Within(TestTimeouts.Convergence).Emit("the log", ct);
        return path;
    }

    /// <summary>Adds a line, unless it is there: the text is its id.</summary>
    private Func<MeshNode, MeshNode> Line(string text) => n =>
        n.ContentAs<ActivityLog>(Mesh.JsonSerializerOptions)! is var log && log.Messages.Any(m => m.Message == text)
            ? n
            : n with { Content = log.Append([new LogMessage(text, LogLevel.Information)]) };

    private async Task<string[]> StoredLines(string path) =>
        (await Stored(path))!.ContentAs<ActivityLog>(Mesh.JsonSerializerOptions)!.Messages.Select(m => m.Message).ToArray();

    /// <summary>
    /// Two lines are added and their owner goes away before either save was answered: both are in the log
    /// afterwards. The first save may end with an error although its line is there, because the log's line
    /// count has moved on. A line can be there twice: the store already held it, or the owner kept the line
    /// and refused only the count, and the repeat adds it again.
    /// </summary>
    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoAddedLines_AreBothKept_WhenTheirOwnerGoesAway(bool stateIsLost)
    {
        var ct = TestContext.Current.CancellationToken;
        var path = await NewLog(ct);
        var created = (await Stored(path))!.Version;
        var flush = _held[path] = new HeldFlush { All = true };
        using var refused = stateIsLost ? StoreRefuses(path) : null;
        Func<MeshNode, MeshNode> AnyLine(string text) => n => n with
        {
            Content = n.ContentAs<ActivityLog>(Mesh.JsonSerializerOptions)!.Append([new LogMessage(text, LogLevel.Information)])
        };
        var first = Save(path, AnyLine("one"));
        await Reached(flush, ct);
        var second = Save(path, AnyLine("two"));
        (await AnsweredWithin(second, PastTheQueueBound, ct)).Should().BeFalse("CONTROL: neither is stored");
        first.IsCompleted.Should().BeFalse("CONTROL: neither is stored");
        flush.All = false;
        await EndTheOwnerOnly(path, ct);
        (await Stored(path))!.Version.Should().Be(stateIsLost ? created : created + 2, "CONTROL: what the store holds of the two lines");
        refused?.Dispose();
        var answers = new[] { await first.WaitAsync(TodaysLimit, ct), await second.WaitAsync(TodaysLimit, ct) };
        answers[1].Kind.Should().Be(NotificationKind.OnNext, answers[1].Exception?.Message ?? "nothing newer than the second line was saved");
        Output.WriteLine($"answers: {answers[0].Kind}, {answers[1].Kind}; stored version {(await Stored(path))!.Version}");
        (await StoredLines(path)).Distinct().Order().Should().Equal("one", "two");
    }
}
