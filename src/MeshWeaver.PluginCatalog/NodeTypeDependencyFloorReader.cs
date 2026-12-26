using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Text.Json;
using MeshWeaver.GitSync;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Plugin.Packaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// The module host's answer to <see cref="INodeTypeDependencyFloor"/> (MeshWeaver#6195): the
/// requirements the package root of a NodeType declares (<c>content.requires</c> on the partition
/// root — <c>Hosting</c> for <c>Hosting/Deployment</c>, which is where every package's
/// <c>index.json</c> lands), judged against the modules THIS process loaded
/// (<see cref="ILoadedPackageModules"/>) by the same rule the import and the installer use
/// (<see cref="PackageDependencyFloorGate.FirstUnmet"/>).
///
/// <para>🚨 <b>And the PLATFORM floor (MeshWeaver#7467).</b> The same root declares
/// <c>minMeshVersion</c>, the platform its sources were written against. A replica on an older
/// image compiled sources a newer replica had synced, and failed on the platform members the floor
/// names (<c>CS1061 'BuildHostsBlock' does not contain a definition for 'PullIdentityClientId'</c>,
/// memex-cloud 2026-10-26). So the root's <c>minMeshVersion</c> is judged FIRST, by the one rule
/// every package lane uses (<see cref="PlatformFloor.Evaluate"/> against
/// <see cref="PackagePlatformFloorGate.RunningVersion"/>): a floor ABOVE the running platform is
/// refused by name ("package X requires platform ≥ N; this instance runs M") and the compile never
/// runs. A floor that cannot be ordered (a source build, an unknown running version) never holds,
/// exactly as on the install lane.</para>
///
/// <para>Absent means "not judged": a root that declares nothing, a root that cannot be read, a
/// dependency with no loaded version here and a range that cannot be read all answer <c>null</c>,
/// and the compile runs as it did before the rule existed. A failed read is logged and abstains —
/// the gate errs towards the compile it replaced, never towards silencing a real one.</para>
/// </summary>
/// <param name="hub">The mesh hub — reads the package root.</param>
/// <param name="modules">What this process has loaded, per package.</param>
/// <param name="logger">Diagnostics.</param>
/// <param name="readBudget">How long one reading may take before it abstains;
/// <see cref="DefaultReadBudget"/> when omitted. See <see cref="Unmet"/> for why it is bounded.</param>
public sealed class NodeTypeDependencyFloorReader(
    IMessageHub hub, ILoadedPackageModules modules, ILogger<NodeTypeDependencyFloorReader>? logger = null,
    TimeSpan? readBudget = null)
    : INodeTypeDependencyFloor
{
    /// <summary>
    /// The default bound on one reading. Both reads behind it answer from memory or one indexed
    /// query on a healthy mesh (the landing service's served snapshot, the path resolver), so the
    /// bound expires only on a reading that went SILENT — never on a slow one.
    /// </summary>
    public static readonly TimeSpan DefaultReadBudget = TimeSpan.FromSeconds(30);

    private readonly TimeSpan budget = readBudget ?? DefaultReadBudget;

    /// <summary>
    /// Whether this process meets the declared dependency floor of the package that owns
    /// <paramref name="nodeTypePath"/> — see <see cref="INodeTypeDependencyFloor.Unmet"/>.
    ///
    /// <para>🚨 <b>Bounded, and an expired bound ABSTAINS.</b> The contract promises exactly one
    /// emission, and neither read behind it can promise that on its own: the path resolver
    /// documents that a resolution whose query loses its Initial snapshot stays SILENT, and that
    /// its caller recovers through the caller's own bound (<c>PathResolutionService</c>, pinned by
    /// <c>PathResolutionCachePoisonTest.HungFirstQuery_DoesNotPoisonCache</c>). This reading sits in
    /// front of every compile and every hydration, and nothing encloses it before Roslyn's own
    /// bound, so a silent read left the NodeType at <c>Compiling</c> for good. An expired bound is
    /// the same outcome as a failed read: logged, not judged, and the compile runs.</para>
    /// </summary>
    /// <param name="nodeTypePath">The NodeType's own path.</param>
    public IObservable<string?> Unmet(string nodeTypePath)
    {
        if (PackageRootOf(nodeTypePath) is not { } root)
            return Observable.Return<string?>(null);
        var access = hub.ServiceProvider.GetRequiredService<AccessService>();
        // 🚨 The platform floor (#7467) needs the root whatever modules this process loaded: an
        // older IMAGE is exactly the replica with nothing newer loaded. It is skipped only where no
        // floor could hold at all (a source build, an unknown running version), so those processes
        // still never read the root for it.
        var running = PackagePlatformFloorGate.RunningVersion(hub);
        var platformJudged = PlatformFloor.CanHold(running);
        // The loaded modules FIRST: a process that loaded no package module (a mesh without a module
        // host, every test mesh) has no dependency floor to judge, and unless its platform floor can
        // hold it never reads the root at all.
        return modules.Read()
            .Take(1)
            .DefaultIfEmpty(ImmutableDictionary<string, LoadedPackageModule>.Empty)
            .SelectMany(loaded => loaded.IsEmpty && !platformJudged
                ? Observable.Return<string?>(null)
                // RunAsSystem (never Observable.Using, #1790): the package root is read as
                // infrastructure, exactly as the compile that asks reads its sources.
                : access.RunAsSystem(() => ReadRoot(hub, root))
                    .Take(1)
                    .SelectMany(node => Judge(root, node, loaded, hub.JsonSerializerOptions, running) is { } unmet
                        ? Observable.Return<string?>(unmet)
                        // 🚨 A CONTENT-ONLY requirement (a package that ships no module, so nothing
                        // is ever loaded for it) is judged against the version its own package root
                        // declares on this mesh — see JudgeContentOnly.
                        : JudgeContentRequirements(access, root, node, loaded)))
            .DefaultIfEmpty(null)
            .Take(1)
            .Timeout(budget, Observable.Throw<string?>(new TimeoutException(
                $"the reading did not answer within {budget.TotalSeconds:0}s")))
            .Catch((Exception ex) =>
            {
                logger?.LogWarning(ex,
                    "Dependency floor of {NodeTypePath}: its package root '{Root}' or the loaded modules "
                    + "could not be read, so the floor is NOT judged and the compile runs (#6195).",
                    nodeTypePath, root);
                return Observable.Return<string?>(null);
            });
    }

    /// <summary>
    /// The content-only half of the floor (memex-cloud 2026-11-29): each requirement of the package
    /// root whose dependency has NO loaded module here is judged against the version the
    /// dependency's own package root declares on this mesh (<see cref="JudgeContentOnly"/>). Reads
    /// only those dependency roots, and only when the package declares such a requirement.
    /// </summary>
    private IObservable<string?> JudgeContentRequirements(
        AccessService access, string root, MeshNode? rootNode,
        IReadOnlyDictionary<string, LoadedPackageModule> loaded)
    {
        return FirstUnmetContent(hub, access, RequiresOf(rootNode, hub.JsonSerializerOptions), loaded)
            .Select(unmet => DescribeContentOnly(root, unmet));
    }

    /// <summary>
    /// The first of <paramref name="requires"/> on a package with no loaded module here that the
    /// version declared by that package's own root on this mesh does not meet, or null. The one
    /// reading behind both halves of the floor: the load of a NodeType and the installer's
    /// <see cref="PackageDependencyFloorGate.Evaluate"/>, so an update the installer admits is one
    /// this mesh can load. Cold; emits once, unless a root read stays silent (the caller bounds it).
    /// </summary>
    /// <param name="hub">The hub the roots are resolved through.</param>
    /// <param name="access">Runs the reads as infrastructure.</param>
    /// <param name="requires">Requirement entries (<c>Store@^4.3.0</c>).</param>
    /// <param name="loaded">Package id → the module this process has loaded for it.</param>
    internal static IObservable<UnmetPackageDependency?> FirstUnmetContent(
        IMessageHub hub, AccessService access, IEnumerable<string> requires,
        IReadOnlyDictionary<string, LoadedPackageModule> loaded)
    {
        var contentOnly = requires
            .Where(r => PackageRequirement.DependencyId(r) is { Length: > 0 } id
                        && !loaded.Keys.Any(k => string.Equals(k, id, StringComparison.OrdinalIgnoreCase)))
            .ToImmutableList();
        if (contentOnly.IsEmpty)
            return Observable.Return<UnmetPackageDependency?>(null);
        // One read per distinct dependency, however many requirements name it.
        var dependencies = contentOnly
            .Select(PackageRequirement.DependencyId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToImmutableList();
        return dependencies.ToObservable()
            .SelectMany(id => access.RunAsSystem(() => ReadRoot(hub, id))
                .Take(1)
                .DefaultIfEmpty(null)
                .Select(dependencyRoot => (id, dependencyRoot)))
            .ToList()
            .Select(read =>
            {
                var roots = read.ToImmutableDictionary(p => p.id, p => p.dependencyRoot, StringComparer.OrdinalIgnoreCase);
                return FirstUnmetContentOnly([.. contentOnly.Select(r =>
                    (r, roots.GetValueOrDefault(PackageRequirement.DependencyId(r))))], hub.JsonSerializerOptions);
            });
    }

    /// <summary>
    /// 🚨 <b>A requirement on a CONTENT-ONLY package is judged too</b> (memex-cloud 2026-11-29). A
    /// package such as <c>Process</c> ships node sources and no module, so nothing is ever LOADED for
    /// it and the loaded-module reading abstained — "absent means not judged". Underwriting 4.6
    /// declares <c>Process@^4.4.0</c>; its sync source advanced it while the instance served
    /// Process 4.3 (the 4.4 update held on its platform floor). Its NodeTypes compiled against the
    /// older Process, failed CS1061/CS0117 on exactly the members 4.4 ships
    /// (<c>RequiresRole</c>, <c>HeldRoles</c>, <c>MenuOffers</c>) and PARKED — the record said
    /// "this code does not compile" about code that compiles wherever the requirement is met.
    ///
    /// <para><b>The rule.</b> The version the dependency's package root declares on this mesh
    /// (<c>content.version</c> — written by its import or install, and the version its sources ARE)
    /// is judged against the range. A two-part series (<c>4.3</c>) stands for any release of it, so
    /// it is refused only when NO release of that series could satisfy the range. A refusal is the
    /// same availability non-verdict as an unmet module floor: Unavailable, never Error, never
    /// parked, and the last good build keeps its coordinates until the dependency lands.</para>
    ///
    /// <para>Abstains, as the rest of the floor does: no dependency root here (not installed — the
    /// install gate's case), a root that declares no version, or a range or version that cannot be
    /// read. Pure.</para>
    /// </summary>
    /// <param name="root">The requiring package's root, for the sentence.</param>
    /// <param name="requirements">Each content-only requirement with its dependency's root as read
    /// (null when it could not be read or does not exist).</param>
    /// <param name="options">The reading hub's serializer options.</param>
    public static string? JudgeContentOnly(
        string root, IReadOnlyList<(string Requirement, MeshNode? DependencyRoot)> requirements,
        JsonSerializerOptions options) =>
        DescribeContentOnly(root, FirstUnmetContentOnly(requirements, options));

    /// <summary>The verdict behind <see cref="JudgeContentOnly"/>: the first requirement the
    /// dependency's root does not meet, or null. Pure.</summary>
    /// <param name="requirements">Each content-only requirement with its dependency's root as read
    /// (null when it could not be read or does not exist).</param>
    /// <param name="options">The reading hub's serializer options.</param>
    internal static UnmetPackageDependency? FirstUnmetContentOnly(
        IReadOnlyList<(string Requirement, MeshNode? DependencyRoot)> requirements, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(requirements);
        foreach (var (requirement, dependencyRoot) in requirements)
        {
            if (VersionOf(dependencyRoot, options) is not { } version || !IsOrderable(version))
                continue;
            bool? satisfied;
            try
            {
                satisfied = SeriesSatisfies(PackageRequirement.RangeOf(requirement), version);
            }
            catch (ArgumentException)
            {
                satisfied = null;
            }
            if (satisfied == false)
                return new UnmetPackageDependency(
                    requirement.Trim(), PackageRequirement.DependencyId(requirement), Module: "", version)
                {
                    ContentOnly = true,
                };
        }
        return null;
    }

    private static string? DescribeContentOnly(string root, UnmetPackageDependency? unmet) =>
        unmet is null
            ? null
            : $"package '{root}' requires {unmet.Requirement}, but this mesh holds package "
              + $"'{unmet.Dependency}' at {unmet.LoadedVersion} (content only — no module), "
              + "which does not satisfy it";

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
    private static IObservable<MeshNode?> ReadRoot(IMessageHub hub, string root) =>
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

    /// <summary>
    /// The judgement over an already-read package root: its <see cref="RequiresOf"/> against what
    /// this process loaded, by <see cref="PackageDependencyFloorGate.FirstUnmet"/>. <c>null</c> when
    /// nothing is declared, nothing declared is unmet, or nothing could be judged. Pure.
    /// </summary>
    /// <param name="root">The package root's path, for the sentence.</param>
    /// <param name="rootNode">The package root as read, or null when it could not be read.</param>
    /// <param name="loaded">Package id → the module this process has loaded for it.</param>
    /// <param name="options">The reading hub's serializer options.</param>
    public static string? Judge(
        string root, MeshNode? rootNode, IReadOnlyDictionary<string, LoadedPackageModule> loaded,
        JsonSerializerOptions options)
        => Judge(root, rootNode, loaded, options, runningPlatformVersion: null);

    /// <summary>
    /// The judgement over an already-read package root, the PLATFORM floor first (#7467): its
    /// <see cref="MinMeshVersionOf"/> against <paramref name="runningPlatformVersion"/> by
    /// <see cref="PlatformFloor.Evaluate"/> (held answers <see cref="DescribePlatform"/>), and then
    /// its <see cref="RequiresOf"/> against what this process loaded. <c>null</c> when nothing is
    /// unmet or nothing could be judged. Pure.
    /// </summary>
    /// <param name="root">The package root's path, for the sentence.</param>
    /// <param name="rootNode">The package root as read, or null when it could not be read.</param>
    /// <param name="loaded">Package id → the module this process has loaded for it.</param>
    /// <param name="options">The reading hub's serializer options.</param>
    /// <param name="runningPlatformVersion">The platform this process runs, or null when unknown
    /// (then the platform floor is not judged).</param>
    public static string? Judge(
        string root, MeshNode? rootNode, IReadOnlyDictionary<string, LoadedPackageModule> loaded,
        JsonSerializerOptions options, string? runningPlatformVersion)
    {
        var platform = PlatformFloor.Evaluate(MinMeshVersionOf(rootNode, options), runningPlatformVersion);
        if (platform.IsHeld)
            return DescribePlatform(root, platform);
        var requires = RequiresOf(rootNode, options);
        return requires.IsEmpty ? null : Describe(root, PackageDependencyFloorGate.FirstUnmet(requires, loaded));
    }

    /// <summary>
    /// The partition root that carries a package's <c>index.json</c> — the first segment of the
    /// NodeType's path — or null when the path names no child of a root (a root itself, or empty).
    /// Pure.
    /// </summary>
    /// <param name="nodeTypePath">The NodeType's path.</param>
    public static string? PackageRootOf(string? nodeTypePath)
    {
        if (string.IsNullOrWhiteSpace(nodeTypePath))
            return null;
        var trimmed = nodeTypePath.Trim('/');
        var slash = trimmed.IndexOf('/');
        return slash <= 0 ? null : trimmed[..slash];
    }

    /// <summary>
    /// The <c>requires</c> entries a package root's content declares, read through JSON so it works
    /// whether the content materialised as the owning package's CLR type or stayed an untyped
    /// <see cref="JsonElement"/>. Anything that is not a string array reads as no requirements. Pure.
    /// </summary>
    /// <param name="root">The package root node, or null when it could not be read.</param>
    /// <param name="options">The reading hub's serializer options.</param>
    public static ImmutableList<string> RequiresOf(MeshNode? root, JsonSerializerOptions options)
    {
        if (root?.Content is not { } content)
            return [];
        var element = content is JsonElement json
            ? json
            : JsonSerializer.SerializeToElement(content, content.GetType(), options);
        if (element.ValueKind != JsonValueKind.Object)
            return [];
        if (!(element.TryGetProperty("requires", out var requires)
              || element.TryGetProperty("Requires", out requires))
            || requires.ValueKind != JsonValueKind.Array)
            return [];
        return [.. requires.EnumerateArray()
            .Where(e => e.ValueKind == JsonValueKind.String)
            .Select(e => e.GetString()!.Trim())
            .Where(text => text.Length > 0)];
    }

    /// <summary>
    /// The <c>minMeshVersion</c> a package root's content declares (camel or Pascal case, typed or
    /// untyped content), or null when it declares none or the value is not a string. Pure.
    /// </summary>
    /// <param name="root">The package root node, or null when it could not be read.</param>
    /// <param name="options">The reading hub's serializer options.</param>
    public static string? MinMeshVersionOf(MeshNode? root, JsonSerializerOptions options)
    {
        if (root?.Content is not { } content)
            return null;
        var element = content is JsonElement json
            ? json
            : JsonSerializer.SerializeToElement(content, content.GetType(), options);
        if (element.ValueKind != JsonValueKind.Object)
            return null;
        if (!(element.TryGetProperty("minMeshVersion", out var floor)
              || element.TryGetProperty("MinMeshVersion", out floor))
            || floor.ValueKind != JsonValueKind.String)
            return null;
        return floor.GetString() is { } text && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;
    }

    /// <summary>
    /// The sentence a HELD platform floor answers (#7467): the package, its declared floor and the
    /// platform this instance runs. Pure.
    /// </summary>
    /// <param name="root">The package root.</param>
    /// <param name="verdict">A <see cref="PlatformFloorKind.Held"/> verdict.</param>
    public static string DescribePlatform(string root, PlatformFloorVerdict verdict) =>
        $"package '{root}' requires platform ≥ {verdict.Floor}; this instance runs {verdict.Running}";

    /// <summary>The sentence <see cref="Unmet"/> returns, or null when nothing is unmet. Pure.</summary>
    /// <param name="root">The package root.</param>
    /// <param name="unmet">The first unmet requirement, or null.</param>
    public static string? Describe(string root, UnmetPackageDependency? unmet) =>
        unmet is null
            ? null
            : $"package '{root}' requires {unmet.Requirement}, but this replica runs '{unmet.Module}' "
              + $"(package '{unmet.Dependency}') at {unmet.LoadedVersion}, which does not satisfy it";
}
