using System;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Persistence;
using MeshWeaver.Hosting.Persistence.Query;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 <b>A live query delivers its Initial ALONE</b> (Doc/Architecture/LiveQueryRequeryCost).
///
/// <para><b>The defect.</b> <see cref="StorageAdapterMeshQueryProvider"/> opened its live route BEFORE it
/// emitted the Initial. A write that landed in between was re-queried at once, and its <c>Added</c> was
/// emitted while <c>OnNext(Initial)</c> was still on the stack. The merge above every provider
/// (<see cref="MeshQuery"/>: <c>RetryTransientConnect</c>, Rx's <c>RetryWhen</c>) DISCARDS an
/// <c>OnNext</c> that arrives while another is in progress. The provider already held the row, so no later
/// re-query announced it again: the node was missing from that live list until it changed.</para>
///
/// <para>Deterministic, with no thread and no clock deciding the order: the in-memory store writes, notifies
/// and answers synchronously, so a write made INSIDE the Initial's handler lands exactly in the window.</para>
/// </summary>
public class LiveQueryInitialIsDeliveredAloneTest
{
    private static readonly JsonSerializerOptions Options = new();
    private const string Base = "acme";
    private const string Watched = "Markdown";

    private static readonly MeshQueryRequest Request =
        MeshQueryRequest.FromQueries([$"namespace:{Base} nodeType:{Watched}"], "system-security");

    private static MeshNode Node(string id) => new(id, Base) { Name = id, NodeType = Watched };

    /// <summary>
    /// The row a reader would miss: written while the reader handles the Initial, it must still arrive
    /// through the production merge.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ARowWrittenWhileTheInitialIsHandled_StillReachesTheReader()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryStorageAdapter();
        await store.Write(Node("before"), Options)
            .Should().Within(TestTimeouts.Convergence).Emit("write the first row", cancellationToken: ct);
        var query = (IMeshQueryCore)new MeshQuery([new StorageAdapterMeshQueryProvider(store)], hub: null!);

        var received = new ReplaySubject<ImmutableHashSet<string>>();
        var rows = ImmutableHashSet<string>.Empty;
        var written = false;
        using var subscription = query.Query<MeshNode>(Request, Options).Subscribe(
            change =>
            {
                rows = change.ChangeType == QueryChangeType.Removed
                    ? rows.Except(change.Items.Select(n => n.Id))
                    : rows.Union(change.Items.Select(n => n.Id));
                if (change.ChangeType == QueryChangeType.Initial)
                    using (store.Write(Node("during"), Options).Subscribe(_ => written = true))
                        written.Should().BeTrue("the store writes synchronously, or the write is not in the window");
                received.OnNext(rows);
            },
            received.OnError);

        await received.Where(r => r.Contains("before") && r.Contains("during"))
            .Should().Within(TestTimeouts.Convergence)
            .Emit("a row written while the reader handles the Initial must reach it afterwards", cancellationToken: ct);
    }

    /// <summary>
    /// The contract that keeps every operator above the provider safe: no frame starts while another is
    /// being handled, and the row written in the window still follows the Initial.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task TheProvider_NeverStartsAFrame_WhileTheInitialIsHandled()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryStorageAdapter();
        var provider = (IMeshQueryCore)new StorageAdapterMeshQueryProvider(store);

        var frames = new ReplaySubject<(QueryChangeType Type, bool DuringInitial)>();
        var handlingInitial = false;
        using var subscription = provider.Query<MeshNode>(Request, Options).Subscribe(
            change =>
            {
                frames.OnNext((change.ChangeType, handlingInitial));
                if (change.ChangeType != QueryChangeType.Initial)
                    return;
                handlingInitial = true;
                using (store.Write(Node("during"), Options).Subscribe())
                    handlingInitial = false;
            },
            frames.OnError);

        var added = await frames.Where(f => f.Type == QueryChangeType.Added)
            .Should().Within(TestTimeouts.Convergence)
            .Emit("the row written while the Initial was handled is announced", cancellationToken: ct);
        added.DuringInitial.Should().BeFalse("an Added that starts inside OnNext(Initial) is dropped by the merge above");
    }
}
