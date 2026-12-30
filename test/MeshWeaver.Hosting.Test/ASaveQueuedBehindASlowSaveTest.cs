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
using Microsoft.Extensions.DependencyInjection;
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
        public readonly AsyncSubject<Unit> Reached = new();
        public readonly AsyncSubject<Exception?> Outcome = new();
        public bool Take() => Interlocked.Exchange(ref _taken, 1) == 0;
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
        }));

    /// <summary>A stored node whose next storage write is held.</summary>
    private async Task<(string Path, HeldFlush Flush)> NewNode(CancellationToken ct)
    {
        var path = $"{TestPartition}/save-{Guid.NewGuid().ToString("N")[..8]}";
        await NodeFactory.CreateNode(MeshNode.FromPath(path) with
        {
            Name = "start", NodeType = "Markdown", State = MeshNodeState.Active,
        }).Should().Within(TestTimeouts.Convergence).Emit("the node", ct);
        (await Save(path, n => n with { Category = "warm" })).Kind.Should().Be(NotificationKind.OnNext, "CONTROL: saves work");
        return (path, _held[path] = new HeldFlush());
    }

    /// <summary>The first value of a signal that ends; a fault after that is written to the output.</summary>
    private async Task<T> Answer<T>(IObservable<T> signal, CancellationToken ct = default) =>
        (await signal.Take(1).ObserveCompletion(ex => Output.WriteLine($"late fault: {ex.Message}"), ct))!;

    private Task<Notification<MeshNode>> Save(string path, Func<MeshNode, MeshNode> change) =>
        Answer(Mesh.ServiceProvider.GetRequiredService<AccessService>()
            .RunAsSystem(() => Mesh.GetWorkspace().GetMeshNodeStream(path).Update(change))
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
        answer.Exception!.Message.Should().Contain("NOT repeated", "and says so");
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
        Output.WriteLine($"both ended after {clock.Elapsed.TotalSeconds:0.0} s: {first.Result.Kind}, {inside.Result.Kind}");
        clock.Elapsed.Should().BeLessThan(TodaysLimit);
        inside.Result.Kind.Should().Be(NotificationKind.OnError, "it relied on a save that was not stored yet");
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
}
