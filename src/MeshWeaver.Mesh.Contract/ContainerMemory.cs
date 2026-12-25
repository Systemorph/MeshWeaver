using System.Globalization;
using System.IO;

namespace MeshWeaver.Mesh;

/// <summary>
/// Whether this process's container is at its memory limit (MeshWeaver#10025). The kernel kills a container
/// that exceeds the limit without telling the process, and the container that replaces it has a new control
/// group, so nothing inside can read afterwards that it happened. What can be known is how close the
/// process was at its last reading.
/// </summary>
internal static class ContainerMemory
{
    /// <summary>The share of the limit from which on the container counts as being at it.</summary>
    internal const double AtLimitShare = 0.9;

    private const string Root = "/sys/fs/cgroup";

    /// <summary>
    /// <c>true</c> or <c>false</c> from the kernel's own accounting, <c>null</c> where there is no limit or no
    /// such accounting (no container, another operating system). Reads three small kernel files; never throws.
    /// </summary>
    /// <param name="root">The control group's directory; the container's own by default.</param>
    internal static bool? IsAtLimit(string root = Root)
    {
        try
        {
            return IsAtLimit(
                File.ReadAllText(Path.Combine(root, "memory.current")),
                File.ReadAllText(Path.Combine(root, "memory.max")),
                File.ReadAllText(Path.Combine(root, "memory.stat")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The decision, from the files' text. Pure.</summary>
    /// <param name="current">The bytes charged to the container.</param>
    /// <param name="max">Its limit, or <c>max</c> for none.</param>
    /// <param name="stat">The breakdown. File cache the kernel takes back by itself (<c>inactive_file</c>) does
    /// not count: a container may sit at its limit with it for ever and never be killed.</param>
    internal static bool? IsAtLimit(string current, string max, string stat)
    {
        if (!TryParse(current, out var used) || !TryParse(max, out var limit) || limit <= 0)
            return null;
        var reclaimable = stat.Split('\n')
            .Select(line => line.Split(' '))
            .Where(parts => parts is ["inactive_file", _])
            .Select(parts => TryParse(parts[1], out var bytes) ? bytes : 0)
            .FirstOrDefault();
        return used - reclaimable >= limit * AtLimitShare;
    }

    private static bool TryParse(string text, out long value) =>
        long.TryParse(text.AsSpan().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value);
}
