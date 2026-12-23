using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Graph.Configuration;

/// <summary>What <see cref="PartitionEviction.EvictPartition"/> established, process by process.</summary>
/// <param name="Partition">The partition.</param>
/// <param name="Closed">How many live hubs were closed, over every process that answered.</param>
/// <param name="Confirmed">The processes that answered that nothing of the partition is left in their memory.</param>
/// <param name="Unconfirmed">The running processes that did not, each with why. Such a process may still
/// answer readers from memory until it restarts.</param>
public sealed record PartitionEvictionOutcome(
    string Partition, int Closed, ImmutableList<string> Confirmed, ImmutableList<string> Unconfirmed)
{
    /// <summary>The outcome as one sentence, for an operator.</summary>
    public string Describe() =>
        $"closed {Closed} hub(s) under '{Partition}' on {Confirmed.Count + Unconfirmed.Count} process(es)"
        + (Unconfirmed.IsEmpty ? "" : $"; NOT confirmed by {string.Join(", ", Unconfirmed)}");
}

/// <summary>
/// Empties the MEMORY of every process of the mesh for one partition: its live hubs, and — when the
/// partition was removed — the routes, reads and query results each process cached for it.
///
/// <para><b>Why.</b> A partition's store is dropped as a whole (<c>DROP SCHEMA</c>), which announces no
/// row, so nothing tells another process that the nodes are gone. That process kept its cached route and
/// its live hub, and went on answering readers — anonymous visitors of a public page included — with the
/// deleted content (MeshWeaver#9954).</para>
///
/// <para><b>How.</b> This process does its own share at once. The others hear an
/// <see cref="ActivationRecycleRequest"/> that names the partition (<c>Admin/_Recycle/{id}</c>, the same
/// durable broadcast a type recycle uses), do theirs, and each write a report. The caller gets the answer
/// once every running process has reported, or after <see cref="ConfirmationBudget"/> with the names of
/// those that did not. It never faults: the store is already gone, and the outcome says what is left.</para>
/// </summary>
public static class PartitionEviction
{
    /// <summary>How long one process waits for the hubs it closed to be down.</summary>
    public static readonly TimeSpan CloseBudget = TimeSpan.FromSeconds(15);

    /// <summary>How long the caller waits for the other processes to report that a REMOVED partition is gone.</summary>
    public static readonly TimeSpan ConfirmationBudget = TimeSpan.FromSeconds(30);

    /// <summary>The same wait when only the hubs are closed: the data stays and nothing depends on the
    /// answer but the log, so one silent process must not hold the caller for long.</summary>
    public static readonly TimeSpan CloseConfirmationBudget = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long a process keeps closing hubs of a removed partition that open AFTER it reported. An opening
    /// that had already read its node when the cached routes were dropped still finishes, a moment later, and
    /// that hub would live on and serve the deleted page.
    /// </summary>
    public static readonly TimeSpan LateOpenWindow = TimeSpan.FromMinutes(2);

    /// <summary>Evicts <paramref name="partition"/> from every process. Cold; emits exactly once; never faults.</summary>
    /// <param name="hub">Any hub outside the partition.</param>
    /// <param name="partition">The partition (first path segment).</param>
    /// <param name="removed">True when the partition's store is gone, so cached answers go too. False closes
    /// the live hubs only: the data stays and the next access opens them again.</param>
    /// <param name="reason">Why — carried onto every disposal and into the request's audit.</param>
    public static IObservable<PartitionEvictionOutcome> EvictPartition(
        this IMessageHub hub, string partition, bool removed, string reason)
        => Observable.Defer(() =>
        {
            // 🚨 Not `GetService<IMessageHub>()`: every hub registers ITSELF under that service, and the caller
            // is usually a request node's own hub (the uninstall executor), whose collection hosts no page.
            var meshHub = hub.GetMeshHub();
            var membership = hub.ServiceProvider.GetService<IClusterMembership>();
            var self = ActivationRecycle.ProcessIdentity(meshHub);
            var roster = membership?.AliveMembers;
            var others = (roster ?? []).Where(m => m != self).ToImmutableList();
            var local = EvictLocal(meshHub, partition, removed, reason);
            // No cluster, or this is its only member: there is nobody else to ask.
            if (membership is null || (roster is not null && others.IsEmpty))
                return local.Select(report => Fold(partition, [(self, report, null)]));
            return local.SelectMany(own => Broadcast(hub, partition, removed, reason, others)
                .Select(answers => Fold(partition,
                [
                    (self, own, null),
                    // A process that left meanwhile took its memory with it.
                    .. answers.Where(a => a.Report is not null
                                          || membership.StateOf(a.Process) != ClusterMemberState.Gone),
                    .. roster is null
                        ? [("the other processes", null, "this cluster cannot list its members")]
                        : Array.Empty<(string, ActivationRecycleReport?, string?)>(),
                ])));
        });

    private static PartitionEvictionOutcome Fold(
        string partition, IReadOnlyCollection<(string Process, ActivationRecycleReport? Report, string? Why)> answers) =>
        new(partition,
            answers.Sum(a => a.Report?.Disposed ?? 0),
            [.. answers.Where(a => a.Report is { Remaining.IsEmpty: true }).Select(a => a.Process)],
            [.. answers.Where(a => a.Report is not { Remaining.IsEmpty: true })
                .Select(a => $"{a.Process} ({(a.Report is { } r ? $"still open: {string.Join(", ", r.Remaining)}" : a.Why ?? "no answer")})")]);

    private static IObservable<ImmutableList<(string Process, ActivationRecycleReport? Report, string? Why)>> Broadcast(
        IMessageHub hub, string partition, bool removed, string reason, ImmutableList<string> others)
    {
        var id = ActivationRecycle.Segment($"{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}"[..30]);
        var requestPath = $"{ActivationRecycleRequest.Namespace}/{id}";
        var expected = others.ToImmutableDictionary(m => $"{requestPath}/{ActivationRecycle.Segment(m)}", m => m,
            StringComparer.OrdinalIgnoreCase);
        var access = hub.ServiceProvider.GetRequiredService<AccessService>();
        ImmutableList<(string, ActivationRecycleReport?, string?)> None(string why) =>
            [.. others.Select(m => (m, (ActivationRecycleReport?)null, (string?)why))];

        if (hub.ServiceProvider.GetService<IMeshInvalidationFeed>() is not { } feed)
            return Observable.Return(None("this process hears no change feed"));

        // The feed is subscribed BEFORE the request is written, so no report can be missed.
        return Observable.Create<ImmutableList<(string, ActivationRecycleReport?, string?)>>(observer =>
            {
                var reported = new AsyncSubject<Unit>();
                var listening = Observable.Create<string>(o => feed.Subscribe(change => o.OnNext(change.Path)))
                    .Where(path => expected.ContainsKey(path))
                    .Scan(ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase), (seen, path) => seen.Add(path))
                    .Where(seen => seen.Count == expected.Count)
                    .Select(_ => Unit.Default)
                    .TakeUntil(Observable.Timer(removed ? ConfirmationBudget : CloseConfirmationBudget, Scheduler.Default))
                    .DefaultIfEmpty(Unit.Default)
                    .Take(1)
                    .Subscribe(reported);
                var asking = ActivationRecycle.Request(hub, new ActivationRecycleRequest
                    {
                        Partition = partition,
                        PartitionRemoved = removed,
                        Reason = reason,
                        RequestedBy = nameof(PartitionEviction),
                    }, id)
                    .SelectMany(ticket => ticket.Accepted
                        ? reported.SelectMany(_ => access.RunAsSystem(() => hub.ReadStoredNodes([.. expected.Keys]).Take(1)))
                            .Select(found => expected
                                .Select(e => (e.Value,
                                    found.TryGetValue(e.Key, out var node)
                                        ? node.ContentAs<ActivationRecycleReport>(hub.JsonSerializerOptions)
                                        : null,
                                    (string?)null))
                                .ToImmutableList())
                        : Observable.Return(None(ticket.Refusal ?? "the request was refused")))
                    .Take(1)
                    .Subscribe(observer);
                return new CompositeDisposable(listening, asking);
            })
            .Catch((Exception ex) =>
            {
                hub.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger(typeof(PartitionEviction))
                    .LogError(ex, "[PartitionEviction] the other processes could not be asked to forget '{Partition}'", partition);
                return Observable.Return(None($"could not be asked: {ex.Message}"));
            });
    }

    /// <summary>
    /// THIS process's share: forget the partition's cached existence, routes, reads and query results
    /// (only when it was <paramref name="removed"/>), then close every live hub at or under it and wait,
    /// bounded, until they are down. Cold; emits the report once.
    /// </summary>
    internal static IObservable<ActivationRecycleReport> EvictLocal(
        IMessageHub meshHub, string partition, bool removed, string reason, string? requestPath = null)
        => Observable.Defer(() =>
        {
            var services = meshHub.ServiceProvider;
            if (removed)
            {
                foreach (var provider in services.GetServices<IPartitionStorageProvider>())
                    provider.ForgetPartition(partition);
                services.GetService<IMeshInvalidationFeed>()?.InvalidateLocal(MeshChangeEvent.Deleted(partition));
                services.GetService<IMeshNodeStreamCache>()?.InvalidatePartition(partition);
            }

            var hosted = services.GetService<HostedHubsCollection>();
            // Listening BEFORE the scan, so no hub falls between the two.
            if (removed && hosted is not null)
                CloseLateOpenings(meshHub, hosted, partition, reason, requestPath);
            var targets = (hosted?.Hubs ?? [])
                .Where(h => h.RunLevel != MessageHubRunLevel.Dead)
                .Select(h => (Hub: h, Path: ActivationRecycle.PathOf(h)))
                .Where(t => IsAtOrUnder(t.Path, partition))
                .ToImmutableList();
            var running = targets
                .Where(t => t.Hub.RunLevel is MessageHubRunLevel.Starting or MessageHubRunLevel.Started)
                .ToImmutableList();
            // 🚨 A closing hub saves its node one last time. Only the process that ran the teardown holds the
            // deletion mark that drops such a save, so any other process would write the deleted rows back.
            // Marked here for exactly as long as the hubs take to close: a partition created again under the
            // same name must not meet the mark. When a hub outlives the wait its mark stays, and the
            // registry's own lifetime (30 s) ends it.
            var tombstones = removed ? services.GetService<RecentlyDeletedRegistry>() : null;
            var marked = tombstones is null ? [] : targets.Select(t => t.Path)
                .Where(path => !tombstones.IsRecentlyDeleted(path)).ToImmutableList();
            foreach (var path in marked)
                tombstones!.MarkDeleted(path);
            foreach (var (target, _) in running)
                Close(target, services, reason, requestPath);

            return targets
                .Select(t => t.Hub.DisposalCompleted.Take(1).DefaultIfEmpty(Unit.Default))
                .MergeInline()
                .TakeUntil(Observable.Timer(CloseBudget, Scheduler.Default))
                .LastOrDefaultAsync()
                .Do(_ =>
                {
                    // Again, now that the hubs are down: a read that arrived in between may have cached the
                    // node from a hub that was still closing.
                    if (removed)
                        services.GetService<IMeshNodeStreamCache>()?.InvalidatePartition(partition);
                    if (targets.All(t => t.Hub.RunLevel == MessageHubRunLevel.Dead))
                        foreach (var path in marked)
                            tombstones!.Clear(path);
                })
                .Select(_ => new ActivationRecycleReport
                {
                    Process = ActivationRecycle.ProcessIdentity(meshHub),
                    Matched = targets.Count,
                    Disposed = running.Count,
                    Paths = [.. running.Select(t => t.Path).Take(ActivationRecycle.MaxReportedPaths)],
                    Remaining = [.. targets.Where(t => t.Hub.RunLevel != MessageHubRunLevel.Dead)
                        .Select(t => t.Path).Take(ActivationRecycle.MaxReportedPaths)],
                    At = DateTimeOffset.UtcNow,
                });
        })
        // The store is gone whatever happens here, so a fault is an unconfirmed process, never a failed teardown.
        .Catch((Exception ex) =>
        {
            meshHub.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger(typeof(PartitionEviction))
                .LogError(ex, "[PartitionEviction] this process could not forget '{Partition}'", partition);
            return Observable.Return(new ActivationRecycleReport
            {
                Process = ActivationRecycle.ProcessIdentity(meshHub),
                Remaining = [$"{partition} ({ex.GetType().Name}: {ex.Message})"],
                At = DateTimeOffset.UtcNow,
            });
        });

    /// <summary>
    /// Closes every hub of the removed partition that opens within <see cref="LateOpenWindow"/>. Only when the
    /// partition's root is NOT stored: one created again under the same name opens its hubs normally.
    /// </summary>
    private static void CloseLateOpenings(
        IMessageHub meshHub, HostedHubsCollection hosted, string partition, string reason, string? requestPath)
    {
        var services = meshHub.ServiceProvider;
        var access = services.GetRequiredService<AccessService>();
        var logger = services.GetService<ILoggerFactory>()?.CreateLogger(typeof(PartitionEviction));
        hosted.HubAdded
            .Select(opened => (Hub: opened, Path: ActivationRecycle.PathOf(opened)))
            .Where(t => IsAtOrUnder(t.Path, partition))
            // The collection announces a hub from its constructor and again once it is built.
            .Distinct(t => t.Hub)
            .TakeUntil(Observable.Timer(LateOpenWindow, Scheduler.Default))
            .TakeUntil(meshHub.DisposalCompleted)
            .SelectMany(t => access.RunAsSystem(() => meshHub.ReadStoredNodes([partition]).Take(1))
                .Select(stored => stored.IsEmpty)
                // Unknown is closed: a hub closed by mistake opens again on the next visit, one left open by
                // mistake serves deleted content.
                .Catch((Exception ex) =>
                {
                    logger?.LogWarning(ex,
                        "[PartitionEviction] could not tell whether '{Partition}' is stored again; closing the hub of '{Path}'",
                        partition, t.Path);
                    return Observable.Return(true);
                })
                .Where(gone => gone)
                .Select(_ => t))
            .Subscribe(
                t =>
                {
                    logger?.LogInformation(
                        "[PartitionEviction] closing the hub of '{Path}': it opened after its partition was removed", t.Path);
                    Close(t.Hub, services, reason, requestPath);
                },
                ex => logger?.LogError(ex, "[PartitionEviction] stopped watching for late openings under '{Partition}'", partition));
    }

    // 🚨 Posted ON the hub, never routed to its address: the store is gone, so the router finds no node there
    // and refuses the delivery — and the hub would live on.
    private static void Close(IMessageHub target, IServiceProvider services, string reason, string? requestPath)
    {
        using (services.GetRequiredService<AccessService>().ImpersonateAsSystem())
            target.Post(new DisposeRequest { Reason = ActivationRecycle.SanitizeReason(reason), CascadedFrom = requestPath },
                o => o.WithTarget(target.Address));
    }

    /// <summary>Whether <paramref name="path"/> is the partition's root or a node inside it. Pure.</summary>
    internal static bool IsAtOrUnder(string path, string partition) =>
        string.Equals(path, partition, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(partition + "/", StringComparison.OrdinalIgnoreCase);
}
