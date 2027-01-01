using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;

namespace MeshWeaver.Hosting;

/// <summary>
/// What held the ThreadPool's threads at one moment of a pause (MeshWeaver#5388), for the end of the
/// <c>[POOLPAUSE]</c> line: how many threads were busy, how many of them waited for a task, what the
/// operating system says the threads were waiting in, and which I/O pools had work running or queued.
///
/// <para><b>What it costs.</b> Nothing until a pause is seen: it reads counters and registers that exist
/// anyway, once, at the moment the queue census is taken, and so at most once per
/// <see cref="ThreadPoolStall.QueueCensusCooldown"/>. It takes no dump and stops no thread.</para>
///
/// <para>It prints code names of the platform's own assemblies and kernel function names, no address, no
/// path and no user. Anything else is <see cref="HubWorkTimes.Other"/>.</para>
/// </summary>
/// <param name="pools">Resolves the I/O pools, or answers null when this process has none.</param>
/// <param name="taskDirectory">The kernel's list of this process's threads; a machine without it prints <c>n/a</c>.</param>
/// <param name="walkLimit">How long the walk over the threads may take; null for <see cref="WalkLimit"/>.</param>
internal sealed class PoolThreadHolders(
    Func<IoPoolRegistry?> pools, string taskDirectory = PoolThreadHolders.OwnThreads, TimeSpan? walkLimit = null)
{
    /// <summary>
    /// The longest the walk over the threads may take. It runs on the heartbeat's thread in the middle of a
    /// pause, so on a throttled machine it would otherwise show up as the late heartbeat it helps to explain.
    /// </summary>
    internal static readonly TimeSpan WalkLimit = TimeSpan.FromMilliseconds(50);

    /// <summary>Where Linux lists the threads of the process that reads it.</summary>
    internal const string OwnThreads = "/proc/self/task";

    /// <summary>The name the runtime gives every ThreadPool worker.</summary>
    internal const string WorkerName = ".NET TP Worker";

    /// <summary>The I/O pools, and the kinds of wait, that one line names.</summary>
    internal const int MaxNamed = 5;

    /// <summary>The threads one reading looks at.</summary>
    internal const int MaxThreads = 1024;

    private const BindingFlags AnyMember =
        BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly Type? RuntimePool = typeof(ThreadPool).Assembly.GetType("System.Threading.PortableThreadPool");

    private static readonly FieldInfo? RuntimePoolInstance = RuntimePool?.GetField("ThreadPoolInstance", AnyMember);

    /// <summary>The runtime's own count of workers inside a synchronous wait for a task; no public API shows it.</summary>
    private static readonly FieldInfo? RuntimeBlockedThreads = RuntimePool?.GetField("_numBlockedThreads", AnyMember);

    /// <summary>Reads everything now. Never throws: a part that cannot be read prints <c>n/a</c>.</summary>
    /// <returns>The fields, led by a space.</returns>
    public string Read()
    {
        ThreadPool.GetMaxThreads(out var most, out _);
        ThreadPool.GetAvailableThreads(out var available, out _);
        return new StringBuilder(256)
            .Append(CultureInfo.InvariantCulture, $" poolBusy={most - available} of {ThreadPool.ThreadCount}")
            .Append(" blockedOnTask=").Append(OrNotRead(BlockedOnTask))
            .Append(" poolWait=").Append(OrNotRead(Waits))
            .Append(" ioPools=").Append(OrNotRead(IoPools))
            .ToString();
    }

    private static string OrNotRead(Func<string?> read)
    {
        try
        {
            return read() ?? "n/a";
        }
        catch (Exception exception)
        {
            return $"n/a ({exception.GetType().Name})";
        }
    }

    private static string? BlockedOnTask() =>
        RuntimePoolInstance?.GetValue(null) is { } pool && RuntimeBlockedThreads?.GetValue(pool) is short blocked
            ? blocked.ToString(CultureInfo.InvariantCulture)
            : null;

    /// <summary>The pool's threads by the kernel function each one sleeps in, most first.</summary>
    private string? Waits()
    {
        if (!Directory.Exists(taskDirectory))
            return null;
        var started = Stopwatch.GetTimestamp();
        var limit = walkLimit ?? WalkLimit;
        var read = new List<string?>();
        var partial = false;
        foreach (var thread in Directory.EnumerateDirectories(taskDirectory))
        {
            if (partial = read.Count == MaxThreads || Stopwatch.GetElapsedTime(started) >= limit)
                break;
            read.Add(WaitOf(thread));
        }

        var waits = read.OfType<string>()
            .GroupBy(wait => wait, StringComparer.Ordinal)
            .Select(group => (Kind: group.Key, Count: group.Count()))
            .OrderByDescending(wait => wait.Count)
            .ThenBy(wait => wait.Kind, StringComparer.Ordinal)
            .ToArray();
        if (waits.Length == 0)
            return partial ? "partial" : null;
        var named = string.Join(", ", waits.Take(MaxNamed)
            .Select(wait => string.Create(CultureInfo.InvariantCulture, $"{wait.Kind} x{wait.Count}")));
        if (waits.Length > MaxNamed)
            named += string.Create(CultureInfo.InvariantCulture, $", other x{waits.Skip(MaxNamed).Sum(wait => wait.Count)}");
        return partial ? named + " partial" : named;
    }

    /// <summary>What one thread is in, or null when it is no pool worker or has just ended.</summary>
    private static string? WaitOf(string thread)
    {
        try
        {
            // "<id> (<name>) <state> …"; the name may hold spaces and brackets.
            var stat = File.ReadAllText(Path.Combine(thread, "stat"));
            var (open, close) = (stat.IndexOf('('), stat.LastIndexOf(')'));
            if (open < 0 || close < open || close + 2 >= stat.Length || stat[(open + 1)..close] != WorkerName)
                return null;
            if (stat[close + 2] == 'R')
                return "running";
            var function = File.ReadAllText(Path.Combine(thread, "wchan")).Trim();
            return function is not ("" or "0") && function.Length <= 64
                   && function.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.')
                ? function
                : "unknown";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The I/O pools with work, those whose work sits on ThreadPool threads first.</summary>
    private string? IoPools()
    {
        if (pools() is not { } registry)
            return null;
        // By the kind of resource only: what follows the colon is the name of one store.
        var busy = registry.Holders()
            .Where(pool => pool.Running > 0 || pool.Waiting > 0)
            .GroupBy(pool => ResourceOf(pool.Name), StringComparer.Ordinal)
            .Select(group => (
                Resource: group.Key,
                Running: group.Sum(pool => pool.Running),
                Waiting: group.Sum(pool => pool.Waiting),
                OnPoolThreads: group.Sum(pool => pool.OnPoolThreads),
                Longest: group.Select(pool => pool.Longest).OfType<IoPoolHolder>()
                    .OrderByDescending(holder => holder.Thread == IoPoolHolderThread.Pool)
                    .ThenByDescending(holder => holder.Held)
                    .FirstOrDefault()))
            .OrderByDescending(pool => pool.OnPoolThreads)
            .ThenByDescending(pool => pool.Waiting)
            .ThenByDescending(pool => pool.Running)
            .ThenBy(pool => pool.Resource, StringComparer.Ordinal)
            .ToArray();
        if (busy.Length == 0)
            return "idle";

        var text = new StringBuilder().AppendJoin("; ", busy.Take(MaxNamed).Select(pool =>
            string.Create(CultureInfo.InvariantCulture,
                $"{pool.Resource} running={pool.Running} waiting={pool.Waiting} onPoolThreads={pool.OnPoolThreads}")
            + (pool.Longest is { } longest
                ? string.Create(CultureInfo.InvariantCulture,
                    $" longest={KindOf(longest.Work)}/{ThreadOf(longest.Thread)} {longest.Held.TotalSeconds:0.00}s")
                : "")));
        if (busy.Length > MaxNamed)
            text.Append(CultureInfo.InvariantCulture, $"; {busy.Length - MaxNamed} more running={busy.Skip(MaxNamed).Sum(pool => pool.Running)}")
                .Append(CultureInfo.InvariantCulture, $" waiting={busy.Skip(MaxNamed).Sum(pool => pool.Waiting)}");
        return text.ToString();
    }

    private static string ResourceOf(string pool)
    {
        var resource = pool.Split(':')[0];
        return resource.Length is > 0 and <= 32 && resource.All(c => char.IsAsciiLetterOrDigit(c) || c is '-')
            ? resource
            : HubWorkTimes.Other;
    }

    private static string ThreadOf(IoPoolHolderThread thread) => thread switch
    {
        IoPoolHolderThread.Pool => "poolThread",
        IoPoolHolderThread.Own => "ownThread",
        _ => "async",
    };

    /// <summary>
    /// The code a piece of work came from, as <c>Type.Method</c>. A subscribe offers only its source, whose
    /// type is the same for every caller, so the first callback behind the source is named instead.
    /// </summary>
    internal static string KindOf(object work) =>
        work is Delegate action
            ? NameOf(action)
            : ThreadPoolQueueCensus.UserCallbackBehind(work, NameOf) ?? HubWorkTimes.Other;

    private static string NameOf(Delegate action)
    {
        var type = action.Method.DeclaringType;
        if (type is null
            || type.Assembly.GetName().Name?.StartsWith("MeshWeaver.", StringComparison.Ordinal) != true
            || InMeshImpersonationGuard.IsInMeshAssembly(type.Assembly))
            return HubWorkTimes.Other;
        // Out of the compiler's closure class, and from "<Method>b__0" to "Method".
        while (type.Name.StartsWith('<') && type.DeclaringType is { } outer)
            type = outer;
        var method = action.Method.Name.TrimStart('<');
        return $"{type.Name.Split('`')[0]}.{method.Split('>')[0]}";
    }
}
