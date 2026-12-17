using System;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Testing.FaultInjection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// <b>A node deleted and created again is read as the NEW node — a "not found" decided for the deleted
/// one never reaches a reader that asked after the recreate.</b>
///
/// <para>Seen as <c>InboxOpenApprovalsTest.APreferencesNodeDeletedAndRecreated_NeverEndsTheFeed</c>
/// timing out on core main: the inbox's background seed write touched the person's preferences node
/// while it was deleted, which opened the node-stream cache's read entry for the path. That entry's
/// request was answered "no node found" — the truth when it was DECIDED — but the answer was still on
/// its way when the test created the node again. The entry was neither faulted nor resolved, so the
/// recreate's change event left it in place; the inbox, told by its existence listing that the node was
/// back, opened the node's stream, joined that entry, received the deleted node's verdict, and — by the
/// read contract — stopped for good.</para>
///
/// <para><b>The forced interleaving.</b> <see cref="FaultInjectingStorageAdapter.DelayNextBatchReadAnswer"/>
/// lets the store DECIDE the route of the deleted path at once and DELIVER that "not found" only on
/// release — after the recreate and after the second reader asked. Nothing waits on a clock.</para>
/// </summary>
public class ARecreateRetiresTheReadOpenedOnTheDeletedNodeTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private FaultInjectingStorageAdapter Storage => Mesh.ServiceProvider.GetRequiredService<FaultInjectingStorageAdapter>();

    private AccessService Access => Mesh.ServiceProvider.GetRequiredService<AccessService>();

    /// <summary>The injector goes in BEFORE the base adds in-memory persistence: it is the store of record.</summary>
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder.AddFaultInjectingStorage());

    private static string NewPath() => $"{TestPartition}/rr{Guid.NewGuid().ToString("N")[..10]}";

    private Task<MeshNode> Create(string path, string name) =>
        Access.RunAsSystem(() => NodeFactory.CreateNode(MeshNode.FromPath(path) with
            {
                NodeType = "Markdown", Name = name, State = MeshNodeState.Active,
            }))
            .Should().Within(TestTimeouts.Convergence).Emit($"'{name}' is created", TestContext.Current.CancellationToken);

    private Task Delete(string path) =>
        Access.RunAsSystem(() => NodeFactory.DeleteNode(path))
            .Should().Within(TestTimeouts.Convergence).Emit("the node is deleted", TestContext.Current.CancellationToken);

    /// <summary>A read of the node through the mesh's stream cache, every notification kept.</summary>
    private ReplaySubject<Notification<MeshNode>> Read(string path, out IDisposable subscription)
    {
        var seen = new ReplaySubject<Notification<MeshNode>>();
        subscription = Access.RunAsSystem(() => Mesh.GetMeshNodeStream(path)).Materialize().Subscribe(seen);
        return seen;
    }

    /// <summary>The reader's first answer: the node's name, or the failure that ended it.</summary>
    private static Task<string> FirstAnswer(IObservable<Notification<MeshNode>> seen, string because)
        => seen.Where(n => n.Kind == NotificationKind.OnError || n.Value is not null)
            .Select(n => n.Kind == NotificationKind.OnNext ? n.Value!.Name ?? string.Empty : $"FAILED: {n.Exception?.Message}")
            .Should().Within(TestTimeouts.Convergence).Emit(because, TestContext.Current.CancellationToken);

    /// <summary>
    /// THE FALSIFIER — a background READ of the deleted path is in flight across the recreate. On main
    /// before the fix, the reader that asks after the recreate joins that read and is told the node does
    /// not exist; so is the background reader. Both must see the recreated node.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AReadInFlightAcrossTheRecreate_NeverHandsTheDeletedNodesVerdictToALaterReader()
    {
        var path = NewPath();
        await Create(path, "first");
        await Delete(path);

        using var delay = Storage.DelayNextBatchReadAnswer(path);
        var background = Read(path, out var backgroundSubscription);
        using var _ = backgroundSubscription;
        await delay.Arrivals.Should().Within(TestTimeouts.Convergence)
            .Emit("the background read's route was decided while the node was gone", TestContext.Current.CancellationToken);

        await Create(path, "second");
        var later = Read(path, out var laterSubscription);
        using var __ = laterSubscription;
        // The "no node found" decided before the recreate is delivered only now.
        delay.Release();

        (await FirstAnswer(later, "the reader that asked after the recreate is answered"))
            .Should().Be("second", "the node exists; the deleted node's verdict is not this reader's answer");
        (await FirstAnswer(background, "the background reader is answered"))
            .Should().Be("second", "a read the cache retired is moved to the node that exists, not ended");
    }

    /// <summary>
    /// The same latch, with the background read opened while the recreate is ADMITTED but not yet
    /// committed. In that window the pipeline's "gone for good" already answers no (an admitted write is
    /// in flight), but the row is still absent, so the read's route is still decided "no node found".
    /// The entry belongs to the deleted incarnation all the same and must be retired by the recreate's
    /// commit; classified by the pipeline's reading it was not, and its late verdict ended both readers.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AReadOpenedWhileTheRecreateIsAdmitted_IsRetiredByItsCommit()
    {
        var path = NewPath();
        await Create(path, "first");
        await Delete(path);

        using var hold = Storage.HoldWrites(path);
        FaultSwitch? delay = null;
        using var recreate = Access.RunAsSystem(() => NodeFactory.CreateNode(MeshNode.FromPath(path) with
            {
                NodeType = "Markdown", Name = "second", State = MeshNodeState.Active,
            }))
            .Subscribe(_ => { }, ex => Output.WriteLine($"recreate ended: {ex.Message}"));
        IDisposable? backgroundSubscription = null;
        try
        {
            await hold.Arrivals.Should().Within(TestTimeouts.Convergence)
                .Emit("the recreate was admitted and reached the store", TestContext.Current.CancellationToken);
            Mesh.ServiceProvider.GetRequiredService<IAddressTombstones>().IsDeleted(path).Should().BeFalse(
                "the premise: with the recreate admitted, the pipeline no longer reads the address as gone");

            // Armed only now, so the recreate's own reads pass untouched.
            delay = Storage.DelayNextBatchReadAnswer(path);
            var backgroundRead = Read(path, out backgroundSubscription);
            await delay.Arrivals.Should().Within(TestTimeouts.Convergence)
                .Emit("the background read's route was decided while the row was still absent",
                    TestContext.Current.CancellationToken);
        }
        finally
        {
            hold.Release();
        }
        using var _ = backgroundSubscription;
        using var ___ = delay;

        var registry = Mesh.ServiceProvider.GetRequiredService<RecentlyDeletedRegistry>();
        await Observable.Interval(TimeSpan.FromMilliseconds(20)).StartWith(0L)
            .Where(_ => !registry.IsRecentlyDeleted(path))
            .Should().Within(TestTimeouts.Convergence)
            .Emit("the recreate commits and supersedes the tombstone", TestContext.Current.CancellationToken);
        var later = Read(path, out var laterSubscription);
        using var __ = laterSubscription;
        // The "no node found" decided while the row was absent is delivered only now.
        delay!.Release();

        (await FirstAnswer(later, "the reader that asked after the recreate is answered"))
            .Should().Be("second", "the node exists; the deleted node's verdict is not this reader's answer");
    }

    /// <summary>
    /// The same latch with the recreate landing while the background read's entry is still being BUILT
    /// (#8957). Its factory read the tombstone and opened the upstream to the deleted incarnation; the
    /// recreate committed and published its change event before the factory returned, so the event found
    /// the entry's Lazy not yet created and retired nothing. The entry was then published flagged as opened
    /// on the deleted address, unresolved and unfaulted, and when the deleted incarnation's "no node found"
    /// landed it ended every reader attached to it — including the one that asked after the recreate.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ARecreateLandingWhileTheEntryIsBeingBuilt_NeverHandsTheDeletedNodesVerdictToAReader()
    {
        var path = NewPath();
        await Create(path, "first");
        await Delete(path);

        var cache = (MeshNodeStreamCache)Mesh.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>();
        var factoryOpened = new AsyncSubject<Unit>();
        // Polled by the parked factory under a bounded spin; set in the finally below so a failing
        // assertion can never strand the worker.
        var released = 0;
        cache.EntryFactoryOpenedForTest = p =>
        {
            if (!string.Equals(p, path, StringComparison.OrdinalIgnoreCase))
                return;
            factoryOpened.OnNext(Unit.Default);
            factoryOpened.OnCompleted();
            SpinWait.SpinUntil(() => Volatile.Read(ref released) != 0, TestTimeouts.Convergence);
        };

        using var delay = Storage.DelayNextBatchReadAnswer(path);
        IDisposable? backgroundSubscription = null;
        ReplaySubject<Notification<MeshNode>>? background = null;
        Task? backgroundOpen = null;
        try
        {
            // The factory blocks on this thread-pool thread, inside the window the defect lives in.
            backgroundOpen = Task.Run(() => background = Read(path, out backgroundSubscription),
                TestContext.Current.CancellationToken);
            await factoryOpened.Should().Within(TestTimeouts.Convergence)
                .Emit("the background read's entry factory opened its upstream to the deleted node",
                    TestContext.Current.CancellationToken);
            cache.EntryFactoryOpenedForTest = null;
            await delay.Arrivals.Should().Within(TestTimeouts.Convergence)
                .Emit("the background read's route was decided while the node was gone",
                    TestContext.Current.CancellationToken);

            // The recreate commits completely — every change event it publishes lands — while the
            // factory is still running.
            await Create(path, "second");
        }
        finally
        {
            Volatile.Write(ref released, 1);
        }
        await backgroundOpen!;
        using var _ = backgroundSubscription;

        var later = Read(path, out var laterSubscription);
        using var __ = laterSubscription;
        // The "no node found" decided for the deleted incarnation is delivered only now.
        delay.Release();

        (await FirstAnswer(later, "the reader that asked after the recreate is answered"))
            .Should().Be("second", "the node exists; the deleted node's verdict is not this reader's answer");
        (await FirstAnswer(background!, "the background reader is answered"))
            .Should().Be("second", "the reader whose entry was built across the recreate is moved, not ended");
    }

    /// <summary>
    /// The deleted node's "no node found" landing INSIDE the retirement (#8962): after the recreate's
    /// change event found the entry eligible (opened on the deleted address, neither resolved nor faulted)
    /// and before it tore the entry down. The verdict ended the readers there and then, and the retirement
    /// that followed signalled an already-terminated subject, so the background reader stayed ended on
    /// the delete instead of moving to the recreated node. The retirement now CLAIMS the entry together
    /// with the eligibility check, and a hydration terminal arriving under the claim is withheld.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ANotFoundLandingInsideTheRetirement_NeverEndsTheRetiredReader()
    {
        var path = NewPath();
        await Create(path, "first");
        await Delete(path);

        var cache = (MeshNodeStreamCache)Mesh.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>();
        using var delay = Storage.DelayNextBatchReadAnswer(path);
        var terminalArrived = 0;
        var landedInsideTheRetirement = 0;
        cache.HydrationTerminalForTest = p =>
        {
            if (string.Equals(p, path, StringComparison.OrdinalIgnoreCase))
                Volatile.Write(ref terminalArrived, 1);
        };
        // Runs on the recreate's change-feed turn, between the eligibility claim and the teardown: the
        // deleted node's verdict is released and must reach the entry's hydration before the turn goes on.
        cache.RetirementClaimedForTest = p =>
        {
            if (!string.Equals(p, path, StringComparison.OrdinalIgnoreCase))
                return;
            delay.Release();
            if (SpinWait.SpinUntil(() => Volatile.Read(ref terminalArrived) != 0, TestTimeouts.Convergence))
                Volatile.Write(ref landedInsideTheRetirement, 1);
        };
        try
        {
            var background = Read(path, out var backgroundSubscription);
            using var _ = backgroundSubscription;
            await delay.Arrivals.Should().Within(TestTimeouts.Convergence)
                .Emit("the background read's route was decided while the node was gone",
                    TestContext.Current.CancellationToken);

            await Create(path, "second");
            Volatile.Read(ref landedInsideTheRetirement).Should().Be(1,
                "the premise: the deleted node's 'no node found' reached the entry inside the retirement window");

            (await FirstAnswer(background, "the background reader is answered"))
                .Should().Be("second", "a reader the cache retired is moved to the node that exists, not ended");
        }
        finally
        {
            cache.RetirementClaimedForTest = null;
            cache.HydrationTerminalForTest = null;
        }
    }

    /// <summary>
    /// A retired reader re-attaching after the cache was DISPOSED (#8962): mesh teardown racing a
    /// recreate. The reader is moved on its own pool lane, and its re-attachment finds the cache gone.
    /// That forced end used to be delivered inline, on the reader's lane — several retired readers then
    /// took their terminals concurrently, the lock-order deadlock shape the release lane exists to
    /// prevent. The terminal now travels the release lane: never inside the re-attachment, and still
    /// delivered (the reader is never stranded).
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AReaderRetiredAcrossTheCachesDisposal_IsToldOnTheReleaseLane()
    {
        var path = NewPath();
        await Create(path, "first");
        await Delete(path);

        var cache = (MeshNodeStreamCache)Mesh.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>();
        using var delay = Storage.DelayNextBatchReadAnswer(path);
        using var insideReattach = new ThreadLocal<bool>();
        var reattached = new AsyncSubject<Unit>();
        cache.ReattachStartingForTest = p =>
        {
            if (!string.Equals(p, path, StringComparison.OrdinalIgnoreCase))
                return;
            insideReattach.Value = true;
            // The mesh tears down between the retirement and the reader's re-attachment.
            cache.Dispose();
        };
        cache.ReattachDoneForTest = p =>
        {
            if (!string.Equals(p, path, StringComparison.OrdinalIgnoreCase))
                return;
            insideReattach.Value = false;
            reattached.OnNext(Unit.Default);
            reattached.OnCompleted();
        };
        var toldInsideReattach = -1;
        var seen = new ReplaySubject<Notification<MeshNode>>();
        using var subscription = Access.RunAsSystem(() => Mesh.GetMeshNodeStream(path)).Materialize()
            .Do(n =>
            {
                if (n.Kind == NotificationKind.OnError)
                    Volatile.Write(ref toldInsideReattach, insideReattach.Value ? 1 : 0);
            })
            .Subscribe(seen);
        await delay.Arrivals.Should().Within(TestTimeouts.Convergence)
            .Emit("the background read's route was decided while the node was gone",
                TestContext.Current.CancellationToken);

        // The recreate's own outcome is not this test's subject: the cache disposes under it.
        using var recreate = Access.RunAsSystem(() => NodeFactory.CreateNode(MeshNode.FromPath(path) with
            {
                NodeType = "Markdown", Name = "second", State = MeshNodeState.Active,
            }))
            .Subscribe(_ => { }, ex => Output.WriteLine($"recreate ended: {ex.Message}"));

        await reattached.Should().Within(TestTimeouts.Convergence)
            .Emit("the retired reader re-attached after the cache was disposed", TestContext.Current.CancellationToken);
        var answer = await FirstAnswer(seen, "the retired reader is told the cache is gone");
        answer.Should().StartWith("FAILED:", "a disposed cache has no current entry to move the reader to");
        Volatile.Read(ref toldInsideReattach).Should().Be(0,
            "the forced end travels the release lane, never inline inside the reader's re-attachment");
    }

    /// <summary>
    /// The same latch opened by a background WRITE — the inbox's own shape: every write pins the path's
    /// read entry, so a write to the deleted path opens the entry whose verdict arrives late.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AWriteInFlightAcrossTheRecreate_NeverHandsTheDeletedNodesVerdictToALaterReader()
    {
        var path = NewPath();
        await Create(path, "first");
        await Delete(path);

        using var delay = Storage.DelayNextBatchReadAnswer(path);
        // The background write's own outcome is not this test's subject (a write to a deleted node fails);
        // its error arm keeps it observed.
        using var write = Access.RunAsSystem(() => Mesh.GetMeshNodeStream(path).Update(n => n with { Name = "background" }))
            .Subscribe(_ => { }, ex => Output.WriteLine($"background write ended: {ex.Message}"));
        await delay.Arrivals.Should().Within(TestTimeouts.Convergence)
            .Emit("the background write's read was routed while the node was gone", TestContext.Current.CancellationToken);

        await Create(path, "second");
        var later = Read(path, out var laterSubscription);
        using var _ = laterSubscription;
        delay.Release();

        (await FirstAnswer(later, "the reader that asked after the recreate is answered"))
            .Should().BeOneOf(["second", "background"], "the node exists; the deleted node's verdict is not this reader's answer");
    }

    /// <summary>
    /// Negative control: with NOTHING in flight across the recreate, the same delete-then-create is read
    /// as the new node — the injector alone, released before the recreate, changes nothing.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task WithNothingInFlight_ARecreatedNodeIsReadAsTheNewNode()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var path = NewPath();
        await Create(path, "first");
        await Delete(path);
        Storage.DelayNextBatchReadAnswer(path).Release();

        await Create(path, "second");
        var later = Read(path, out var laterSubscription);
        using var _ = laterSubscription;
        (await FirstAnswer(later, "the reader is answered")).Should().Be("second");
    }

    /// <summary>
    /// The tombstone's verdict while a recreate is on its way to the store. The store publishes the row
    /// on its own change feed INSIDE the commit — listings see it — and the tombstone is superseded only
    /// on the write's emission after that, so a reader reacting to the listing could reach the old,
    /// disposing hub while the tombstone still said "gone for good" and be told the node will never
    /// come back. A write the storage guard admitted therefore already answers "not gone"; the
    /// resurrection guard (<see cref="RecentlyDeletedRegistry.IsRecentlyDeleted"/>) is unchanged.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AnAdmittedRecreate_IsNeverReportedAsGoneForGood()
    {
        var path = NewPath();
        await Create(path, "first");
        await Delete(path);
        var tombstones = Mesh.ServiceProvider.GetRequiredService<IAddressTombstones>();
        var registry = Mesh.ServiceProvider.GetRequiredService<RecentlyDeletedRegistry>();
        tombstones.IsDeleted(path).Should().BeTrue("the premise: the address was just deleted");

        using var hold = Storage.HoldWrites(path);
        using var recreate = Access.RunAsSystem(() => NodeFactory.CreateNode(MeshNode.FromPath(path) with
            {
                NodeType = "Markdown", Name = "second", State = MeshNodeState.Active,
            }))
            .Subscribe(_ => { }, ex => Output.WriteLine($"recreate ended: {ex.Message}"));
        await hold.Arrivals.Should().Within(TestTimeouts.Convergence)
            .Emit("the recreate was admitted by the guard and reached the store", TestContext.Current.CancellationToken);

        tombstones.IsDeleted(path).Should().BeFalse(
            "a recreate is on its way to the store: the address is not gone for good, so a disposing hub must answer 'retry'");
        registry.IsRecentlyDeleted(path).Should().BeTrue(
            "the resurrection guard still holds until the write commits");

        hold.Release();
        await Access.RunAsSystem(() => Mesh.GetMeshNodeStream(path)).Where(n => n?.Name == "second")
            .Should().Within(TestTimeouts.Convergence).Emit("the recreate commits", TestContext.Current.CancellationToken);
        tombstones.IsDeleted(path).Should().BeFalse("the recreate superseded the tombstone");
    }

    /// <summary>The registry's own contract, without a mesh: an admitted write lifts "gone for good" only while it is in flight.</summary>
    [Fact]
    public void AnAdmittedWrite_LiftsGoneForGood_OnlyWhileInFlight()
    {
        var registry = new RecentlyDeletedRegistry();
        registry.MarkDeleted("a/b");
        registry.IsDeleted("a/b").Should().BeTrue();
        using (registry.AdmitWrite(["a/other"]))
            registry.IsDeleted("a/b").Should().BeTrue("a write to another path says nothing about this one");
        using (registry.AdmitWrite(["a/b"]))
        {
            registry.IsDeleted("a/b").Should().BeFalse("a write to the path is on its way to the store");
            registry.IsRecentlyDeleted("a/b").Should().BeTrue("a write in flight never licenses a resurrecting save");
        }
        registry.IsDeleted("a/b").Should().BeTrue("a write that settled without superseding (it failed) restores the verdict");
    }
}
