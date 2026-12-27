using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Text.Json;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Plugin.Packaging;
using Microsoft.Extensions.DependencyInjection;

namespace MeshWeaver.GitSync;

/// <summary>
/// The version a CONTENT-ONLY package (one that ships no module) has on this mesh, and whether it meets a
/// requirement: the one rule the load of a NodeType, the installer and the GitSync import share, so what
/// one of them writes is what the others accept (MeshWeaver#9390).
/// </summary>
public static class ContentPackageVersions
{
    /// <summary>
    /// Whether <paramref name="version"/>, as a package root declares it, satisfies
    /// <paramref name="requirement"/> (<c>Store@^4.3.0</c>). Null when either side cannot be read, which no
    /// caller treats as met or unmet. Pure.
    /// </summary>
    /// <param name="requirement">The requirement entry.</param>
    /// <param name="version">The version the dependency's package root declares.</param>
    public static bool? Satisfies(string requirement, string version)
    {
        if (!IsOrderable(version))
            return null;
        try
        {
            return SeriesSatisfies(PackageRequirement.RangeOf(requirement), version);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// The version each of <paramref name="packages"/> declares on its root here. A package that is not on
    /// this mesh, or whose root declares no version, is absent. Emits once, unless a root read stays silent
    /// (the caller bounds it).
    /// </summary>
    /// <param name="hub">The hub the roots are resolved through.</param>
    /// <param name="packages">Package ids.</param>
    internal static IObservable<ImmutableDictionary<string, string>> Read(IMessageHub hub, IEnumerable<string> packages)
    {
        var access = hub.ServiceProvider.GetService<AccessService>();
        return packages.Distinct(StringComparer.OrdinalIgnoreCase).ToObservable()
            .SelectMany(id => access.RunAsSystem(() => ReadRoot(hub, id))
                .Take(1)
                .Select(root => (Id: id, Version: VersionOf(root, hub.JsonSerializerOptions))))
            .Where(read => read.Version is not null)
            .ToList()
            .Select(read => read.ToImmutableDictionary(p => p.Id, p => p.Version!, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The <c>version</c> a package root's content declares (camel or Pascal case, typed or untyped
    /// content), or null when it declares none or the value is not a string. Pure.
    /// </summary>
    /// <param name="root">The package root node, or null when it could not be read.</param>
    /// <param name="options">The reading hub's serializer options.</param>
    public static string? VersionOf(MeshNode? root, JsonSerializerOptions options)
    {
        if (root?.Content is not { } content)
            return null;
        var element = content is JsonElement json
            ? json
            : JsonSerializer.SerializeToElement(content, content.GetType(), options);
        if (element.ValueKind != JsonValueKind.Object)
            return null;
        if (!(element.TryGetProperty("version", out var version)
              || element.TryGetProperty("Version", out version))
            || version.ValueKind != JsonValueKind.String)
            return null;
        return version.GetString() is { } text && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;
    }

    /// <summary>
    /// 🚨 The package root as PERSISTED, read through the path resolver — the same authoritative,
    /// change-feed-invalidated read routing itself resolves an address with — and NEVER through the
    /// root's own hub. This read sits on the activation path: hydrating or compiling a NodeType is
    /// what an instance's activation waits for, and a package root is commonly an instance of a
    /// type its own package defines (<c>Store</c> is a <c>Store/Catalog</c>). Reading it through
    /// its hub made activating that root wait for itself, until the read's budget ran out and the
    /// floor was silently not judged. Emits the node, or null when the path names no node of its
    /// own (an ancestor match, a partition-root virtual match, or nothing).
    /// </summary>
    /// <param name="hub">The hub the path is resolved through.</param>
    /// <param name="root">The package root's path.</param>
    public static IObservable<MeshNode?> ReadRoot(IMessageHub hub, string root) =>
        hub.ServiceProvider.GetRequiredService<IPathResolver>().ResolvePath(root)
            .Take(1)
            .Select(resolution => resolution is { Node: { } node }
                                  && string.IsNullOrEmpty(resolution.Remainder)
                                  // Case-insensitive, as the resolver itself matches paths: a
                                  // NodeType reference may spell its root differently from the
                                  // persisted node (`hosting/Deployment` against `Hosting`), and
                                  // discarding that root would leave the floor NOT JUDGED.
                                  && string.Equals(resolution.Prefix.Trim('/'), root, StringComparison.OrdinalIgnoreCase)
                ? node
                : null);

    /// <summary>Whether <paramref name="version"/> is a numeric <c>MAJOR.MINOR[.PATCH]</c>, optionally
    /// with a pre-release or build suffix — the only shape this rule orders. Pure.</summary>
    private static bool IsOrderable(string version)
    {
        var core = version;
        var cut = core.IndexOfAny(['-', '+']);
        if (cut >= 0)
            core = core[..cut];
        var parts = core.Split('.');
        return parts.Length is 2 or 3 && parts.All(p => p.Length > 0 && p.All(char.IsAsciiDigit));
    }

    /// <summary>
    /// Whether <paramref name="version"/> satisfies <paramref name="range"/>, where a bare two-part
    /// series (<c>4.3</c>) stands for ANY release of it: false only when no release of the series
    /// could satisfy the range. An open range (<c>^</c>, <c>~</c>, <c>&gt;=</c>, <c>&gt;</c>) is judged
    /// at the series' highest patch; an exact pin (<c>4.4.2</c>, <c>=4.4.2</c>) is met by the series
    /// that carries it, judged on MAJOR.MINOR alone. A full version is judged as it is. Pure.
    /// </summary>
    private static bool? SeriesSatisfies(string range, string version)
    {
        var parts = version.Split('.');
        if (parts.Length != 2)
            return PackageRequirement.Satisfies(range, version);
        var constraint = range.Trim();
        var open = constraint.Length == 0 || constraint == "*" || constraint[0] is '^' or '~' or '>';
        if (open)
            return PackageRequirement.Satisfies(constraint, $"{version}.999999");
        var pin = (constraint.StartsWith('=') ? constraint[1..] : constraint).Trim();
        var cut = pin.IndexOfAny(['-', '+']);
        var pinParts = (cut >= 0 ? pin[..cut] : pin).Split('.');
        if (pinParts.Length < 2 || !pinParts.All(p => p.Length > 0 && p.All(char.IsAsciiDigit)))
            return null;
        return int.Parse(pinParts[0]) == int.Parse(parts[0]) && int.Parse(pinParts[1]) == int.Parse(parts[1]);
    }
}
