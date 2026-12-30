using System;
using System.Collections.Concurrent;
using System.Linq;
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
    /// <summary>Shorter than the queue's own 5 s backstop, so a save answered inside it was let through
    /// while the first one was still unsaved.</summary>
    private static readonly TimeSpan WhileHeld = TimeSpan.FromSeconds(double.Parse(Environment.GetEnvironmentVariable("MW_HELD") ?? "2.5", System.Globalization.CultureInfo.InvariantCulture));

    private readonly FirstFlush _first = new();

    /// <summary>Holds the first flush of the armed path; what happens on release is the test's choice.</summary>
    private sealed class FirstFlush
    {
        private string? _path;
        public readonly AsyncSubject<Unit> Held = new();
        public readonly AsyncSubject<Exception?> Outcome = new();
        public void Arm(string path) => Volatile.Write(ref _path, path);
        public bool Take(string path) => string.Equals(path, Volatile.Read(ref _path), StringComparison.OrdinalIgnoreCase)
            && Interlocked.Exchange(ref _path, null) is not null;
        public void End(Exception? error) { Outcome.OnNext(error); Outcome.OnCompleted(); }
    }

    private sealed class Flush(IMessageHub hub, FirstFlush first) : IPostCommitFlush
    {
        private readonly StoragePostCommitFlush _inner = new(hub);

        public IObservable<bool> Flush_(MeshNode node)
        {
            var registry = hub.ServiceProvider.GetRequiredService<PostCommitFlushRegistry>();
            registry.Claim(node.Path, node.Version);
            first.Held.OnNext(Unit.Default);
            first.Held.OnCompleted();
            return first.Outcome.SelectMany(error =>
                {
                    if (error is null)
                        return _inner.Flush(node);
                    // As the production flush: the refusal is noted, the claim is given back.
                    registry.NoteRefused(node.Path, node.Version);
                    return Observable.Throw<bool>(error);
                })
                .Finally(() => registry.Release(node.Path, node.Version));
        }

        IObservable<bool> IPostCommitFlush.Flush(object committed)
            => committed is MeshNode node && first.Take(node.Path) ? Flush_(node) : _inner.Flush(committed);

        public bool WasRefused(object live) => _inner.WasRefused(live);
        public void PublishUpdated(object committed) => _inner.PublishUpdated(committed);
    }

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder.ConfigureServices(services =>
        {
            services.AddSingleton<IPostCommitFlush>(sp => new Flush(sp.GetRequiredService<IMessageHub>(), _first));
            return services;
        }));

    private async Task<string> NewNode(CancellationToken ct)
    {
        var path = $"{TestPartition}/save-{Guid.NewGuid().ToString("N")[..8]}";
        await NodeFactory.CreateNode(MeshNode.FromPath(path) with
        {
            Name = "start", NodeType = "Markdown", State = MeshNodeState.Active,
        }).Should().Within(TestTimeouts.Convergence).Emit("the node", ct);
        await Save(path, n => n with { Category = "warm" });
        _first.Arm(path);
        return path;
    }

    private Task<Notification<MeshNode>> Save(string path, Func<MeshNode, MeshNode> change) =>
        Mesh.ServiceProvider.GetRequiredService<AccessService>()
            .RunAsSystem(() => Mesh.GetWorkspace().GetMeshNodeStream(path).Update(change))
            .Take(1).Materialize().Take(1).ToTask();

    private Task<MeshNode?> Stored(string path) =>
        Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>().Read(path, Mesh.JsonSerializerOptions).FirstAsync().ToTask();

    private Task<MeshNode?> Owned(string path) => Mesh.ServiceProvider.GetRequiredService<AccessService>()
        .RunAsSystem(() => Mesh.GetMeshNode(path)).FirstAsync().ToTask();

    private async Task<bool> AnsweredWhileHeld(Task save)
        => await Task.WhenAny(save, Task.Delay(WhileHeld, TestContext.Current.CancellationToken)) == save;

    private async Task Settle(string path)
    {
        // Past the owner's 200 ms persistence sampler and any re-attempt.
        await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Output.WriteLine($"owner name={(await Owned(path))?.Name} v{(await Owned(path))?.Version}; store name={(await Stored(path))?.Name} v{(await Stored(path))?.Version}");
    }

    /// <summary>The store refuses the first save: its owner keeps the applied state, does not take it back.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ARefusedSave_IsReported_AndTheOwnerKeepsTheAppliedState()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = await NewNode(ct);
        var first = Save(path, n => n with { Name = "first" });
        await _first.Held.FirstAsync().ToTask(ct);
        (await AnsweredWhileHeld(first)).Should().BeFalse("it is not stored yet");
        (await Owned(path))!.Name.Should().Be("first", "the owner applied it");
        (await Stored(path))!.Name.Should().Be("start", "CONTROL: the store holds nothing of it");
        _first.End(new InvalidOperationException("the store refused the write"));
        (await first).Kind.Should().Be(NotificationKind.OnError, "the store refused it");
        (await Owned(path))!.Name.Should().Be("first", "the owner does not take the applied state back");
        (await Save(path, n => n with { Category = "second" })).Kind.Should().Be(NotificationKind.OnNext);
        await Settle(path);
        (await Stored(path))!.Name.Should().Be("first", "the next save stores the whole node");
        (await Stored(path))!.Category.Should().Be("second");
    }

    /// <summary>The same change asked for twice: the second answer may not come before the change is stored.</summary>
    [Fact(Timeout = 120_000)]
    public async Task TheSameSaveAgain_IsNotCalledStored_BeforeItIs()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = await NewNode(ct);
        var first = Save(path, n => n with { Name = "first" });
        var again = Save(path, n => n with { Name = "first" });
        await _first.Held.FirstAsync().ToTask(ct);
        var early = await AnsweredWhileHeld(again);
        var stored = (await Stored(path))!.Name;
        Output.WriteLine($"second save answered while the first was held: {early}; store name={stored}");
        _first.End(new InvalidOperationException("the store refused the write"));
        await first;
        (early && stored != "first").Should().BeFalse("a save was answered as stored although the store did not hold it");
    }

    /// <summary>The first save's storage write ends with the owner's teardown; the writer repeats it. The later save stays the last word.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheLaterSave_StaysTheLastWord_WhenTheFirstIsRepeated(bool recycleTheOwner)
    {
        var ct = TestContext.Current.CancellationToken;
        var path = await NewNode(ct);
        var first = Save(path, n => n with { Name = "first" });
        var second = Save(path, n => n with { Name = "second" });
        await _first.Held.FirstAsync().ToTask(ct);
        Output.WriteLine($"second save answered while the first was held: {await AnsweredWhileHeld(second)}");
        if (recycleTheOwner)
            Mesh.GetHostedHub(new Address(path), HostedHubCreation.Never)!.Dispose();
        else
            _first.End(new ObjectDisposedException("owner"));
        var answers = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(60), ct);
        Output.WriteLine("answers: " + string.Join(" | ", answers.Select(a => $"{a.Kind} {a.Exception?.Message}")));
        await Settle(path);
        (await Owned(path))!.Name.Should().Be("second", "the later save is the last word at the owner");
        (await Stored(path))!.Name.Should().Be("second", "and in the store");
    }

    /// <summary>The first save's storage write runs only after the second save: the older state may not replace the newer row.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AnOlderStorageWriteThatRunsLate_DoesNotReplaceTheNewerRow()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = await NewNode(ct);
        var first = Save(path, n => n with { Name = "first" });
        var second = Save(path, n => n with { Name = "second" });
        await _first.Held.FirstAsync().ToTask(ct);
        Output.WriteLine($"second save answered while the first was held: {await AnsweredWhileHeld(second)}");
        _first.End(null);
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(60), ct);
        await Settle(path);
        (await Stored(path))!.Name.Should().Be("second");
    }
}
