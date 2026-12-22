using System.Collections.Immutable;
using System.Text.Json;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// THE HOST GATE of a listed package: the platforms it declares it needs
/// (<see cref="PackageManifest.Hosts"/>) against the platform this instance's deployment states
/// (<see cref="ConfigurationKey"/>).
///
/// <para>Open on an UNSTATED side: a package that names no host, and an instance that states no
/// platform, behave as before the gate existed. Closed only on a stated difference, so a host that says
/// what it is never gets a package that cannot load on it (MeshWeaver#9199).</para>
/// </summary>
public static class PackageHosts
{
    /// <summary>The deployment configuration key naming the host platform (<c>InstanceSetup__HostPlatform</c>), e.g. <c>mac</c>.</summary>
    public const string ConfigurationKey = "InstanceSetup:HostPlatform";

    /// <summary>
    /// Whether a package declaring <paramref name="hosts"/> runs on <paramref name="hostPlatform"/>.
    /// Case- and space-insensitive; blank entries name nothing. Pure.
    /// </summary>
    /// <param name="hosts">The package's declared hosts; null or empty for any host.</param>
    /// <param name="hostPlatform">The deployment's <see cref="ConfigurationKey"/>; null or blank when it states none.</param>
    public static bool Runs(IEnumerable<string>? hosts, string? hostPlatform)
    {
        var declared = (hosts ?? []).Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h.Trim()).ToList();
        return declared.Count == 0
               || string.IsNullOrWhiteSpace(hostPlatform)
               || declared.Contains(hostPlatform.Trim(), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The <c>hosts</c> a package root's content declares, or null when it declares none. A bare string
    /// (<c>"hosts": "mac"</c>) is read as the one-element list it means, so that slip cannot switch the
    /// gate off. Pure.
    /// </summary>
    /// <param name="content">The root node's content object.</param>
    internal static ImmutableList<string>? Read(JsonElement content)
    {
        if (!content.TryGetProperty("hosts", out var hosts))
            return null;
        IEnumerable<string?> named = hosts.ValueKind switch
        {
            JsonValueKind.String => [hosts.GetString()],
            JsonValueKind.Array => hosts.EnumerateArray()
                .Where(h => h.ValueKind == JsonValueKind.String).Select(h => h.GetString()),
            _ => [],
        };
        var list = named.OfType<string>().Select(h => h.Trim()).Where(h => h.Length > 0).ToImmutableList();
        return list.IsEmpty ? null : list;
    }
}
