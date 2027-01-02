using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Linq;
using System.Text.Json;
using MeshWeaver.Data;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Mesh;

/// <summary>The durable trace of a write conflict, shared by the store's version guard and by a node hub's
/// own save (<see cref="OwnNodeSave"/>).</summary>
internal static class WriteConflictRecord
{
    /// <summary>
    /// Records the conflict as an activity at <c>{path}/_Activity/write-conflict-{latest version}</c>, with one
    /// warning per member whose value was not stored. Best effort: a failure is logged and never faults the
    /// save it describes, and a conflict on such a record writes no record.
    /// </summary>
    /// <returns>Emits once, when the record is written, failed (logged) or skipped.</returns>
    internal static IObservable<Unit> Write(
        IStorageAdapter storage, string path, long staleVersion, MeshNode latest,
        ImmutableList<string> merged, ImmutableList<string> overwritten,
        JsonSerializerOptions options, ILogger? logger)
    {
        if (string.IsNullOrEmpty(path)
            || path.Contains("/_Activity/", StringComparison.OrdinalIgnoreCase))
            return Observable.Return(Unit.Default);

        var latestVersion = latest.Version;
        var messages = ImmutableList<LogMessage>.Empty
            .Add(new LogMessage(
                $"A write at Version={staleVersion} lost the race against the durable Version={latestVersion} "
                + $"on '{path}' and was merged into it.",
                LogLevel.Information)
                .WithKey("activity.writeConflict.merged",
                    ("staleVersion", staleVersion), ("latestVersion", latestVersion), ("path", path)));
        // The durable row's PROVENANCE — the same identification the warning above carries, kept on
        // the durable trace because a portal's logs are gone long before someone opens this node
        // (#2403). A MainNode outside this path's own partition names a cross-partition mirror.
        messages = messages.Add(new LogMessage(
            $"The durable row: nodeType='{latest.NodeType}' name='{latest.Name}' "
            + $"category='{latest.Category}' mainNode='{latest.MainNode}' "
            + $"lastModifiedBy='{latest.LastModifiedBy}'.",
            LogLevel.Information)
            .WithKey("activity.writeConflict.durableRow",
                ("nodeType", latest.NodeType), ("name", latest.Name), ("category", latest.Category),
                ("mainNode", latest.MainNode), ("lastModifiedBy", latest.LastModifiedBy)));
        messages = overwritten.Aggregate(messages, (acc, member) => acc.Add(
            new LogMessage(
                $"'{member}' was not auto-resolvable — the newer value was kept and the losing write's value dropped.",
                LogLevel.Warning)
                .WithKey("activity.writeConflict.memberOverwritten", ("member", member))));
        messages = merged.Aggregate(messages, (acc, member) => acc.Add(
            new LogMessage($"'{member}' was merged — both writes' content survives.", LogLevel.Information)
                .WithKey("activity.writeConflict.memberMerged", ("member", member))));

        // 🚨 The id is keyed on the DURABLE version alone, never on the losing writer's. One record
        // per durable revision is the right granularity ("this revision had a conflict") AND it is
        // what bounds the litter: a wedged owner mints an INCREASING version on every retry
        // (834, 835, 836 … against a stuck 2423 — the #725/#872 fork shape), so a stale-version-keyed
        // id would accumulate one satellite per retry, forever. Re-recording overwrites the same node
        // at Version = 1, which the store's equal-version rule accepts, so this can never conflict
        // with itself. Which losing version lost is in the message text.
        var activityNamespace = $"{path}/_Activity";
        var id = $"write-conflict-{latestVersion}";
        var activity = new MeshNode(id, activityNamespace)
        {
            Name = $"Write conflict on {path}",
            // "Activity" — the canonical activity node type. The node already lands in `_Activity`
            // (so path routing put it in the right table regardless), but the stray "ActivityLog"
            // type kept it out of every `nodeType:Activity` query, including the running-activities
            // stripe and the activity feed a write-conflict most needs to surface in.
            NodeType = "Activity",
            MainNode = path,
            State = MeshNodeState.Active,
            Version = 1,
            LastModified = DateTimeOffset.UtcNow,
            Content = new ActivityLog(ActivityCategory.WriteConflict)
            {
                Id = id,
                HubPath = path,
                AffectedPaths = [path],
                End = DateTime.UtcNow,
                Status = overwritten.IsEmpty
                    ? ActivityStatus.Succeeded
                    : ActivityStatus.Warning,
            }.Append(messages)
        };

        return storage.Write(activity, options)
            .Take(1)
            .Select(_ => Unit.Default)
            .DefaultIfEmpty(Unit.Default)
            .Catch<Unit, Exception>(ex =>
            {
                logger?.LogWarning(ex,
                    "[WriteConflict] could not record the write-conflict activity for {Path}; the conflict itself "
                    + "was resolved and is reported in the preceding warning.", path);
                return Observable.Return(Unit.Default);
            });
    }
}
