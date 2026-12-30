using System.Globalization;
using System.Text;
using MeshWeaver.Messaging;

namespace MeshWeaver.Hosting;

/// <summary>What the process has used of its processors so far.</summary>
/// <param name="Cpu">The processor time of the process.</param>
/// <param name="Throttled">How long the kernel held the container back at its processor limit, added up over the
/// processors; null when that cannot be read.</param>
/// <param name="Processors">The processors the process may use.</param>
internal readonly record struct ProcessorUse(TimeSpan Cpu, TimeSpan? Throttled, int Processors);

/// <summary>Reads <see cref="ProcessorUse"/> for this process.</summary>
/// <param name="cpuStatPath">The control group's <c>cpu.stat</c>, or null when this machine has none.</param>
internal sealed class ProcessorUseProbe(string? cpuStatPath)
{
    /// <summary>The probe for the machine it runs on.</summary>
    public ProcessorUseProbe()
        : this(new[] { "/sys/fs/cgroup/cpu.stat", "/sys/fs/cgroup/cpu/cpu.stat" }.FirstOrDefault(File.Exists))
    {
    }

    /// <summary>Takes one reading.</summary>
    /// <returns>The reading.</returns>
    public ProcessorUse Read() => new(Environment.CpuUsage.TotalTime, Throttled(), Environment.ProcessorCount);

    private TimeSpan? Throttled()
    {
        if (cpuStatPath is null)
            return null;
        try
        {
            return ThrottledIn(File.ReadAllText(cpuStatPath));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The throttled time in a <c>cpu.stat</c>: microseconds in version 2, nanoseconds in version 1.</summary>
    /// <param name="cpuStat">The file's text.</param>
    /// <returns>The time, or null when the file does not state it.</returns>
    internal static TimeSpan? ThrottledIn(string cpuStat)
    {
        foreach (var line in cpuStat.Split('\n', StringSplitOptions.TrimEntries))
        {
            if (line.Split(' ') is not [var name, var text]
                || !long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                continue;
            if (name == "throttled_usec")
                return TimeSpan.FromMicroseconds(value);
            if (name == "throttled_time")
                return TimeSpan.FromMicroseconds(value / 1000);
        }

        return null;
    }
}

/// <summary>
/// The end of a <c>[POOLPAUSE]</c> line (MeshWeaver#5388): whether the processors were busy during the pause,
/// and what the hubs did in it. The start of the line says that threads were held; it cannot say whether they
/// were computing or waiting, nor for whom.
/// </summary>
/// <param name="readProcessors">Reads the processor counters.</param>
/// <param name="hubWork">The hubs' work, or null when it is not measured in this process.</param>
internal sealed class PauseUse(Func<ProcessorUse> readProcessors, HubWorkTimes? hubWork)
{
    /// <summary>The kinds of long work a line names.</summary>
    internal const int MaxNamed = 5;

    private TimeSpan since;
    private ProcessorUse before;

    /// <summary>Counts from here on.</summary>
    /// <param name="now">The heartbeat's clock.</param>
    public void Restart(TimeSpan now)
    {
        since = now;
        before = readProcessors();
        hubWork?.Restart();
    }

    /// <summary>What was used since <see cref="Restart"/>.</summary>
    /// <param name="now">The heartbeat's clock.</param>
    /// <returns>The fields, led by a space.</returns>
    public string Render(TimeSpan now)
    {
        var after = readProcessors();
        var text = new StringBuilder(256)
            .Append(CultureInfo.InvariantCulture, $" cpu={Seconds(after.Cpu - before.Cpu)}")
            .Append(CultureInfo.InvariantCulture, $" of {Seconds((now - since) * after.Processors)} processors={after.Processors}")
            .Append(" throttled=").Append(after.Throttled - before.Throttled is { } throttled ? Seconds(throttled) : "n/a");
        if (hubWork?.Read() is not { } hubs)
            return text.Append(" hubWork=n/a").ToString();

        text.Append(" hubWork=").Append(Seconds(hubs.Held));
        if (hubs.Untimed > 0)
            text.Append(CultureInfo.InvariantCulture, $" untimed={hubs.Untimed}");
        if (hubs.Long.Count == 0)
            return text.ToString();

        text.Append(CultureInfo.InvariantCulture, $" long(>{HubWorkTimes.LongerThan.TotalMilliseconds:0}ms): ")
            .AppendJoin("; ", hubs.Long.Take(MaxNamed).Select(entry => string.Create(CultureInfo.InvariantCulture,
                $"{entry.Kind.Message}/{(entry.Kind.OnGrain ? "grain" : "other")} x{entry.Count} {Seconds(entry.Total)} max {Seconds(entry.Longest)}")));
        if (hubs.Long.Count > MaxNamed)
            text.Append(CultureInfo.InvariantCulture,
                $"; {hubs.Long.Count - MaxNamed} more {Seconds(hubs.Long.Skip(MaxNamed).Aggregate(TimeSpan.Zero, (sum, entry) => sum + entry.Total))}");
        return text.ToString();
    }

    private static string Seconds(TimeSpan value) =>
        string.Create(CultureInfo.InvariantCulture, $"{Math.Max(0, value.TotalSeconds):0.00}s");
}
