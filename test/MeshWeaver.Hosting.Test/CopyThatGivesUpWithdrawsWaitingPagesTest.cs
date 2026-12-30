using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Hosting.Persistence;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 MeshWeaver#10467: a copy that has answered "failed" starts no further write.
///
/// <para><b>The defect.</b> Each target create of a copy has a budget of its own, which ends after the
/// copy's. On a slow store the copy gave up while most of its creates still waited for their turn, and
/// they went on to write for seconds after the caller had been told that the copy failed.</para>
///
/// <para><b>What must hold.</b> When the copy gives up, a create that has not started to write is
/// withdrawn and never written; one that is being written finishes, and the answer names it. So every
/// row that is at the target in the end was counted or named in the answer. A move keeps its source and
/// a repeated move finishes it.</para>
///
/// <para>The store writes one row at a time (<see cref="HotRowLaneStorageAdapter"/>), each target insert
/// takes <see cref="InsertCost"/>, and there are more pages than fit into <see cref="Budget"/>.</para>
/// </summary>
public class CopyThatGivesUpWithdrawsWaitingPagesTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Because =
        "the copy's (and the move's) verdict deadline on a store that writes too slowly is the behaviour under test";

    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan InsertCost = TimeSpan.FromMilliseconds(900);
    private static readonly TimeSpan Window = Budget + TimeSpan.FromSeconds(15);
    private const int TooMany = 10;

    private readonly HotRowLaneStorageAdapter _store = new(new InMemoryStorageAdapter());
    private readonly GivingUp _givingUp = new();

    /// <summary>Emits when a verdict deadline reports: after the copy decided, before it answers.</summary>
    private sealed class GivingUp : ITimeoutTerminalObserver
    {
        private readonly AsyncSubject<Unit> _reported = new();

        public IObservable<Unit> Reported => _reported.AsObservable();

        public void OnTimeoutTerminal(TimeoutTerminal terminal)
        {
            _reported.OnNext(Unit.Default);
            _reported.OnCompleted();
        }
    }

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder.ConfigureServices(services =>
        {
            // Registered BEFORE the bootstrap's TryAddSingleton, so this IS the store of record.
            services.AddSingleton<IStorageAdapter>(_store);
            services.AddSingleton<ITimeoutTerminalObserver>(_givingUp);
            // A small reserve keeps production's proportions: a create's own cutoff lies after the copy's
            // deadline, so the creates still wait when the copy gives up.
            return services.AddSingleton(new MeshOperationOptions
            {
                Timeout = Budget,
                NestingReserve = TimeSpan.FromMilliseconds(500),
            });
        }));

    [Fact(Timeout = 120000)]
    [ExpectsTimeoutTerminal(TimeoutTerminalKinds.LifecycleStalled, Because)]
    public async Task APlainCopyThatGivesUp_WritesNothingMore_AndNamesWhatIsStillBeingWritten()
    {
        var ct = TestContext.Current.CancellationToken;
        var source = await SeedTree("plain", TooMany, ct);
        var target = NewPath("plain-target");
        SlowTree(target, TooMany, InsertCost);

        var answer = await Copy(source, target).Should().Within(Window)
            .Emit("the copy answers at its deadline", cancellationToken: ct);
        Output.WriteLine(answer.Error ?? "(no error)");
        answer.Success.Should().BeFalse("ten pages do not fit into the budget");
        answer.Written.Should().NotBeEmpty("the copy was writing, only too slowly");

        var stored = await StoredWhenTheStoreIsIdle(target, TooMany, ct);
        Output.WriteLine($"answered {answer.Written.Count} written, stored in the end: {stored.Count}");
        stored.Count.Should().BeLessThanOrEqualTo(answer.Written.Count + 1,
            "the store writes one row at a time, so at most one write was running when the copy gave up");
        stored.Count.Should().BeLessThan(TooMany + 1, "the pages that had not started were withdrawn");
        AssertEveryRowIsAccountedFor(answer, stored);
        answer.Error.Should().Contain($" of {TooMany + 1} written", "the answer says how many pages are at the target");
        answer.Error.Should().Contain("withdrawn before they started and not written");
        (await Stored(source, TooMany, ct)).Count.Should().Be(TooMany + 1, "a copy never touches its source");
    }

    [Fact(Timeout = 120000)]
    [ExpectsTimeoutTerminal(TimeoutTerminalKinds.LifecycleStalled, Because)]
    public async Task AMoveWhoseCopyGivesUp_KeepsTheWholeSource_AndARepeatedMoveFinishes()
    {
        var ct = TestContext.Current.CancellationToken;
        var source = await SeedTree("move", TooMany, ct);
        var target = NewPath("move-target");
        var before = await Stored(source, TooMany, ct);
        SlowTree(target, TooMany, InsertCost);

        var failed = await Move(source, target).Should().Within(Window)
            .Emit("the move answers inside its budget", cancellationToken: ct);
        Output.WriteLine(failed.Error ?? "(no error)");
        failed.Success.Should().BeFalse();
        failed.RejectionReason.Should().Be(NodeMoveRejectionReason.Unavailable, "nothing refused the move: it may be repeated");
        (await Stored(source, TooMany, ct)).Count.Should().Be(TooMany + 1,
            "the source is deleted only after every page is confirmed at the target");

        // Repeated at once, while a page may still be being written.
        SlowTree(target, TooMany, TimeSpan.Zero);
        var repeated = await Move(source, target).Should().Within(Window)
            .Emit("the repeated move answers", cancellationToken: ct);
        repeated.Success.Should().BeTrue(repeated.Error ?? "the repeated move continues from what is there");
        var after = await Stored(target, TooMany, ct);
        after.Count.Should().Be(TooMany + 1, "every page arrived");
        (await Stored(source, TooMany, ct)).Should().BeEmpty("the move is finished");
        foreach (var node in after)
        {
            var original = before.Single(b => b.Id == node.Id || (b.Path == source && node.Path == target));
            node.CreatedBy.Should().Be(original.CreatedBy, "a move keeps the author");
            node.CreatedDate.Should().Be(original.CreatedDate, "a move keeps the creation time");
        }
    }

    /// <summary>
    /// The page's write ends in the moment between the copy's decision and its answer: driven by the
    /// deadline's own report, not by a race of two clocks. The page is at the target, so the answer must
    /// name it and must not call it withdrawn.
    /// </summary>
    [Fact(Timeout = 120000)]
    [ExpectsTimeoutTerminal(TimeoutTerminalKinds.LifecycleStalled, Because)]
    public async Task AWriteThatEndsAsTheCopyGivesUp_IsNamedInTheAnswer_AndStays()
    {
        var ct = TestContext.Current.CancellationToken;
        var source = await SeedTree("edge", 1, ct);
        var target = NewPath("edge-target");
        _store.HoldInsert($"{target}/p00", _givingUp.Reported);

        var answer = await Copy(source, target).Should().Within(Window)
            .Emit("the copy answers", cancellationToken: ct);
        Output.WriteLine(answer.Error ?? "(no error)");
        answer.Success.Should().BeFalse("the write had not ended when the deadline fired");

        var stored = await StoredWhenTheStoreIsIdle(target, 1, ct);
        stored.Count.Should().Be(2, "a write that has started finishes, and what it wrote stays");
        AssertEveryRowIsAccountedFor(answer, stored);
        answer.Error.Should().Contain("1 of 2 written");
        answer.Error.Should().NotContain("withdrawn", "nothing was waiting: the page was being written");
    }

    /// <summary>
    /// A page the target refuses does not end the copy: the other pages go on. When the deadline then
    /// fires, the refused page has its own verdict and is neither withdrawn nor being written.
    /// </summary>
    [Fact(Timeout = 120000)]
    [ExpectsTimeoutTerminal(TimeoutTerminalKinds.LifecycleStalled, Because)]
    public async Task APageRefusedBeforeTheCopyGivesUp_IsNamedAsFailed()
    {
        var ct = TestContext.Current.CancellationToken;
        var source = await SeedTree("refused", TooMany, ct);
        var target = NewPath("refused-target");
        var taken = $"{target}/p05";
        await CreatePage(taken, ct);
        SlowTree(target, TooMany, InsertCost);

        var answer = await Copy(source, target).Should().Within(Window)
            .Emit("the copy answers at its deadline", cancellationToken: ct);
        Output.WriteLine(answer.Error ?? "(no error)");
        answer.Success.Should().BeFalse();
        answer.Error.Should().Contain("; 1 failed: " + taken, "the page was refused before the copy gave up");

        var stored = await StoredWhenTheStoreIsIdle(target, TooMany, ct);
        AssertEveryRowIsAccountedFor(answer, stored.Where(n => n.Path != taken).ToList());
    }

    /// <summary>The control: a slow copy that fits into its budget is not touched.</summary>
    [Fact(Timeout = 120000)]
    public async Task ASlowCopyThatFitsIntoItsBudget_Succeeds()
    {
        var ct = TestContext.Current.CancellationToken;
        const int pages = 3;
        var source = await SeedTree("fits", pages, ct);
        var target = NewPath("fits-target");
        SlowTree(target, pages, InsertCost);

        var answer = await Copy(source, target).Should().Within(Window)
            .Emit("the copy answers", cancellationToken: ct);
        answer.Success.Should().BeTrue(answer.Error ?? "four writes of 0.9 s fit into 6 s");
        (await Stored(target, pages, ct)).Count.Should().Be(pages + 1);
    }

    /// <summary>Starting to write and being withdrawn exclude each other, whoever comes first.</summary>
    [Fact]
    public void ACreateIsNeverBothStartedAndWithdrawn()
    {
        var registry = new CopyCreateRegistry();
        for (var round = 0; round < 2000; round++)
        {
            var group = registry.Open();
            var turns = Enumerable.Range(0, 4)
                .Select(i => (Path: $"p/{i}", Turn: registry.TurnFor(group.Id, $"p/{i}", new StoreWriteTurn())))
                .ToArray();
            var started = new bool[turns.Length];
            Parallel.Invoke(
                () => group.GiveUp(),
                () =>
                {
                    for (var i = 0; i < turns.Length; i++)
                        started[i] = turns[i].Turn?.TryStart() == true;
                });
            // Decided once: asking again answers what the raced call decided.
            var givenUp = group.GiveUp();
            for (var i = 0; i < turns.Length; i++)
                givenUp.Started.Contains(turns[i].Path).Should().Be(started[i]);
            registry.Close(group);
            registry.TurnFor(group.Id, "p/late", new StoreWriteTurn())?.TryStart()
                .Should().BeFalse("a create that arrives after its copy has answered must not write");
        }
        registry.TurnFor(null, "p/other", new StoreWriteTurn()).Should().BeNull("a create of no copy is not tracked");
        registry.TurnFor("another-mesh/1", "p/other", new StoreWriteTurn()).Should().BeNull();
    }

    private static void AssertEveryRowIsAccountedFor(CopyNodeResponse answer, IReadOnlyCollection<MeshNode> stored)
    {
        foreach (var path in stored.Select(n => n.Path).Except(answer.Written, StringComparer.OrdinalIgnoreCase))
            (answer.Error ?? "").Should().Contain("still being written: " + path,
                "a page that is at the target was counted as written, or named as still being written");

        // A withdrawn page answers at once; the verdict must count it all the same.
        (Count(@"(\d+) of \d+ written") + Count(@"(\d+) still being written") + Count(@"(\d+) withdrawn before they started") + Count(@"(\d+) failed: "))
            .Should().Be(Count(@"\d+ of (\d+) written"), "every planned page is in exactly one group: " + answer.Error);

        int Count(string pattern)
            => System.Text.RegularExpressions.Regex.Match(answer.Error ?? "", pattern) is { Success: true } found
                ? int.Parse(found.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)
                : 0;
    }

    private void SlowTree(string root, int pages, TimeSpan cost)
    {
        foreach (var path in Tree(root, pages))
            _store.SlowInsert(path, cost);
    }

    private static IEnumerable<string> Tree(string root, int pages)
        => Enumerable.Range(0, pages).Select(i => $"{root}/p{i:00}").Prepend(root);

    private IObservable<CopyNodeResponse> Copy(string from, string to)
        => ObserveNodeOperation(new CopyNodeRequest(from, to)).Select(d => d.Message).Take(1);

    private IObservable<MoveNodeResponse> Move(string from, string to)
        => ObserveNodeOperation(new MoveNodeRequest(from, to)).Select(d => d.Message).Take(1);

    /// <summary>What is stored once every write queued so far, and any create that could still write, is over.</summary>
    private async Task<IReadOnlyList<MeshNode>> StoredWhenTheStoreIsIdle(string root, int pages, CancellationToken ct)
    {
        // Longer than a create's own budget: a create that was not withdrawn has written or given up by then.
        await Observable.Timer(Budget + TimeSpan.FromSeconds(1))
            .Should().Within(Window).Emit(cancellationToken: ct);
        await _store.HoldLane(TestPartition, TimeSpan.Zero)
            .Should().Within(Window).Emit("the lane is idle", cancellationToken: ct);
        return await Stored(root, pages, ct);
    }

    private async Task<IReadOnlyList<MeshNode>> Stored(string root, int pages, CancellationToken ct)
        => await Tree(root, pages)
            .Select(p => ((IStorageAdapter)_store).Read(p, Mesh.JsonSerializerOptions).DefaultIfEmpty(null).Take(1))
            .Concat()
            .SelectMany(n => n is null ? Observable.Empty<MeshNode>() : Observable.Return(n))
            .ToList()
            .Select(l => (IReadOnlyList<MeshNode>)l.ToImmutableList())
            .Should().Within(TestTimeouts.Convergence).Emit(cancellationToken: ct);

    private static string NewPath(string prefix) => $"{TestPartition}/{prefix}-{Guid.NewGuid().ToString("N")[..8]}";

    private async Task<string> SeedTree(string prefix, int pages, CancellationToken ct)
    {
        var root = NewPath(prefix);
        foreach (var path in Tree(root, pages))
            await CreatePage(path, ct);
        return root;
    }

    private async Task CreatePage(string path, CancellationToken ct)
        => await NodeFactory.CreateNode(MeshNode.FromPath(path) with
            {
                Name = path.Split('/')[^1],
                NodeType = "Markdown",
                State = MeshNodeState.Active,
            })
            .Should().Within(TestTimeouts.Convergence).Emit(cancellationToken: ct);

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        _store.Dispose();
    }
}
