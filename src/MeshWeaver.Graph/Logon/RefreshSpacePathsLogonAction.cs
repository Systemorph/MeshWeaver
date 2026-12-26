using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace MeshWeaver.Graph.Logon;

/// <summary>
/// Keeps the home page's path MANIFESTS on the user's own profile — <see cref="User.SpacePaths"/>
/// (the partition-root spaces the user can read) and <see cref="User.SharedPaths"/> (the scopes in
/// other partitions they were granted) — so the home anchors its queries on them
/// (<c>path:a|b|c</c>) and painting it issues no mesh-wide query at all.
///
/// <para>🚨 <b>Why this moved here from the render path.</b> Both reads are mesh-wide by nature: a
/// partition root lives in its own partition, and a share grant lives in the GRANTING partition
/// (Doc/Architecture/UnanchoredSecurityReads). The home ran them on EVERY render — measured on the
/// public instance 2026-10-04 as a <c>UNION ALL</c> over 251 partition schemas, ~1.3 s each, whose
/// relation locks also queue every anchored read on the database behind them (the apps band
/// included). Maintainer, 2026-10-04: "installed apps must be in manifest on user's home. only this
/// must be read … rest must be slow, page must load quickly". So the read runs once per logon
/// session, in the background, and the render reads the profile it already streams.</para>
///
/// <para><b>EveryLogon</b>, because the answer changes: spaces are created and grants are issued
/// after a user's first logon. The cost is bounded the way every every-logon action's must be — two
/// bounded reads, and a write only when either list actually changed.</para>
///
/// <para>Runs as the LOGGING-ON USER, which is what makes the lists correct: the reads are access
/// filtered for exactly the person whose home will list them. A list scopes what the home LISTS,
/// never what the user may open — a stale list hides a space from the home until the next logon,
/// and grants nothing.</para>
/// </summary>
public sealed class RefreshSpacePathsLogonAction : ILogonAction
{
    /// <inheritdoc />
    public string Id => "platform.refresh-space-paths";

    /// <inheritdoc />
    public LogonActionMode Mode => LogonActionMode.EveryLogon;

    /// <summary>Early: nothing else depends on it, and the sooner the home's manifest is fresh the
    /// sooner a first-time home repaints with its spaces.</summary>
    public int Order => 10;

    /// <summary>Bound on each mesh-wide read. A slow store costs this logon's refresh — the home keeps
    /// the lists from the previous one — never the logon.</summary>
    private static readonly TimeSpan QueryBound = TimeSpan.FromSeconds(20);

    /// <summary>The root leg the home used to run per render: every partition root that is a Space.
    /// Mesh-wide by nature, and it says so (#3202 — fan-out is opt-in).</summary>
    internal const string SpaceRootsQuery =
        "namespace: is:main is:content nodeType:Space select:path,id,namespace,nodeType "
        + ParsedQuery.CrossPartitionQualifier;

    /// <summary>The share grants naming this user — the read the home's "shared with me" leg used to
    /// run per render.</summary>
    internal static string SharedGrantsQuery(string owner) =>
        MeshWideQuery.Declare($"nodeType:AccessAssignment content.accessObject:{owner}");

    /// <summary>What a read that got no complete answer waits before it is asked again. A refused search is the
    /// normal case here: the slots were busy, and they come free within seconds.</summary>
    internal IReadOnlyList<TimeSpan> RetryDelays { get; init; } = [TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)];

    /// <summary>
    /// Queues the refresh and answers at once: the sign-in and the actions behind this one do not wait for it.
    /// Refreshes take turns, one per process (<see cref="SignInRefreshQueue"/>), and one that does not happen is a
    /// Warning there.
    /// </summary>
    public IObservable<LogonActionOutcome> Run(LogonActionContext context)
    {
        var services = context.Hub.ServiceProvider;
        if (!string.IsNullOrEmpty(context.UserPath)
            && services.GetService<IMeshService>() is { } mesh
            && services.GetService<SignInRefreshQueue>() is { } queue
            && services.GetService<LogonActionRunner>() is { } runner)
            queue.Enqueue(context.UserPath, () => Refresh(mesh, runner, context));
        return Observable.Return(LogonActionOutcome.Nothing);
    }

    /// <summary>
    /// The refresh itself: both lists read COMPLETELY, then written together in one patch. Any other end is a fault,
    /// and a fault writes nothing, so the previous lists stay.
    /// </summary>
    private IObservable<Unit> Refresh(IMeshService mesh, LogonActionRunner runner, LogonActionContext context)
    {
        var access = context.Hub.ServiceProvider.GetService<AccessService>();
        var owner = context.UserPath;
        // Sequential, not Zip/Merge: two concurrent fan-outs per logon is twice the lock pressure
        // this action exists to remove from the render path. The identity is set for each read, because the
        // second one starts on whatever thread the first one answered on.
        IObservable<IReadOnlyCollection<MeshNode>> Read(string query) =>
            Complete(() => access.RunAs(context.Identity, () => Initial(mesh, query)), RetryDelays);
        return Read(SpaceRootsQuery)
            .SelectMany(roots => Read(SharedGrantsQuery(owner))
                .Select(grants => Decide(SpacePathsFrom(roots, owner), UserActivityLayoutAreas.SharedTargetPaths(grants, owner))))
            .SelectMany(outcome => runner.CommitLater(this, outcome, context));
    }

    /// <summary>
    /// Asks again, after each delay in turn, until there is an answer; then the last fault stands. A fault that asking
    /// again cannot change ends the turn at once, so nobody behind it waits for it. The storage layer's refusal has a
    /// type this assembly does not know, so what is named here is the certain kind, and everything else is asked again.
    /// </summary>
    internal static IObservable<T> Complete<T>(Func<IObservable<T>> read, IReadOnlyList<TimeSpan> delays, int asked = 0) =>
        Observable.Defer(read).Catch<T, Exception>(ex => asked >= delays.Count || IsCertain(ex)
            ? Observable.Throw<T>(ex)
            : Observable.Timer(delays[asked]).SelectMany(_ => Complete(read, delays, asked + 1)));

    private static bool IsCertain(Exception fault) =>
        fault is ArgumentException or FormatException or NotSupportedException or UnauthorizedAccessException;

    private static IObservable<IReadOnlyCollection<MeshNode>> Initial(IMeshService mesh, string query) =>
        mesh.Query<MeshNode>(MeshQueryRequest.FromQuery(query))
            .Where(change => change.ChangeType == QueryChangeType.Initial)
            .Take(1)
            // An answer that lost rows is no answer: a list cut from it would hide a space until the next sign-in.
            .Select(change => change.SnapshotIncomplete || change.SilentProviders is { Count: > 0 }
                ? throw new InvalidOperationException("The answer is incomplete: a provider dropped a read or did not answer.")
                : (IReadOnlyCollection<MeshNode>)change.Items.ToArray())
            .Timeout(QueryBound);

    /// <summary>
    /// The partition-root space paths from the root read, the owner's own home excluded (it is the
    /// home's own leg), distinct and sorted so an unchanged answer compares equal. Pure.
    /// <para>🚨 A space is a place PEOPLE work together. The platform's own partitions — the
    /// <see cref="WellKnownPartitions.Platform"/> set and the <see cref="WellKnownPartitions.Fleet"/>
    /// partitions every instance runs on (Doc, Ops, Plugins, Agent, Skill, Provider, …) — carry a
    /// <c>Space</c> root for plumbing reasons, but they are reached through their apps
    /// (Documentation, Threads, Settings, Administration), never listed as the viewer's spaces.</para>
    /// </summary>
    internal static IReadOnlyList<string> SpacePathsFrom(IEnumerable<MeshNode> roots, string owner) =>
        Normalize(roots
            .Select(n => n.Path?.Trim('/'))
            .Where(p => !string.IsNullOrEmpty(p) && !p!.Contains('/'))
            .Where(p => !string.Equals(p, owner, StringComparison.OrdinalIgnoreCase))
            .Where(p => !IsPlatformOwnedPartition(p!))
            .Select(p => p!));

    /// <summary>Whether a partition belongs to the platform rather than to people:
    /// <see cref="WellKnownPartitions.Platform"/> OR <see cref="WellKnownPartitions.Fleet"/>
    /// (case-insensitive). Deliberately NOT named like
    /// <c>PlatformAdminGrantRepair.IsPlatformPartition</c>, which answers a narrower question and is
    /// false for every Fleet partition. Pure.</summary>
    internal static bool IsPlatformOwnedPartition(string partition) =>
        WellKnownPartitions.Platform.Contains(partition) || WellKnownPartitions.Fleet.Contains(partition);

    /// <summary>
    /// The profile change for a fresh answer: the two lists, written together — or a change that
    /// keeps the profile as it is when neither list differs, so the runner's no-op detection skips
    /// the write. Decided against the profile the runner hands the change (its rebase re-runs it on
    /// fresher state), never against a copy read earlier. Pure.
    /// </summary>
    internal static LogonActionOutcome Decide(IReadOnlyList<string> spaces, IReadOnlyList<string> shared)
    {
        var s = Normalize(spaces);
        var g = Normalize(shared);
        return LogonActionOutcome.Profile(user => Apply(user, s, g));
    }

    /// <summary>The user with the two lists replaced — the SAME instance when neither changed. Pure.</summary>
    internal static User Apply(User user, IReadOnlyList<string> spaces, IReadOnlyList<string> shared) =>
        SameList(user.SpacePaths, spaces) && SameList(user.SharedPaths, shared)
            ? user
            : user with { SpacePaths = spaces, SharedPaths = shared };

    private static IReadOnlyList<string> Normalize(IEnumerable<string> paths) =>
        paths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static bool SameList(IReadOnlyList<string>? stored, IReadOnlyList<string> fresh) =>
        Normalize(stored ?? []).SequenceEqual(fresh, StringComparer.OrdinalIgnoreCase);
}
