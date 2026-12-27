using System.Collections.Immutable;
using System.Text.Json;

namespace MeshWeaver.PluginCatalog;

/// <summary>Why a landed module build is held back.</summary>
public enum ModuleHoldKind
{
    /// <summary>The package's own requirement is not met.</summary>
    Requirement,
    /// <summary>The package requires one that is held back.</summary>
    RequiresHeldPackage,
    /// <summary>Another package stays on the build that runs now, and that build does not work with this one.</summary>
    NeededByRunningPackage,
    /// <summary>The default install could not clear the package: a gate refusal, an ownership hold, missing
    /// parameters or an unreadable install record.</summary>
    NotCleared,
}

/// <summary>
/// One module whose newest landed build is held back while the mesh stays on the build it runs (#9295): what
/// is held, by which package, since when, and what ends it. A hold can last for weeks, and the log says it
/// once per change, so the wave records it beside the module sets for the surfaces that show it.
/// </summary>
/// <param name="Name">The held module.</param>
/// <param name="PackagePath">The mesh path of the install record that landed it, when recorded.</param>
/// <param name="Kind">Why it is held.</param>
/// <param name="Generation">The landed generation that is NOT in the set.</param>
/// <param name="Version">Its version, when known.</param>
/// <param name="RunningVersion">The version the mesh stays on, or null when it runs none or none is recorded.</param>
/// <param name="HeldBy">The package that has to change before the hold ends.</param>
/// <param name="Requirement">The requirement that is not met, as declared; null when nothing states it.</param>
/// <param name="Since">When this build was first held (UTC).</param>
public sealed record ModuleHold(
    string Name, string? PackagePath, ModuleHoldKind Kind, string Generation, string? Version,
    string? RunningVersion, string HeldBy, string? Requirement, DateTimeOffset Since)
{
    /// <summary>What is held, by which package, and what ends it.</summary>
    /// <returns>The sentence, without the module's name.</returns>
    public string Describe() =>
        $"{Version ?? "the newest build"} is held back since {Since.UtcDateTime:yyyy-MM-dd HH:mm}Z"
        + (RunningVersion is { Length: > 0 } running ? $" ({running} stays)" : "")
        + Kind switch
        {
            ModuleHoldKind.Requirement =>
                $": it requires {Requirement}, which is not met; ends when a fitting '{HeldBy}' lands or its own requirement changes",
            ModuleHoldKind.RequiresHeldPackage =>
                $": it requires '{HeldBy}', which is held back itself; ends with that hold",
            ModuleHoldKind.NotCleared =>
                $": the default install could not clear '{HeldBy}' (its log line names the gate); ends when a pass clears it",
            _ => $": '{HeldBy}' stays on the build that runs now, which requires {Requirement}; "
                 + $"ends when '{HeldBy}' moves to a build that fits or is uninstalled",
        };
}

/// <summary>
/// The holds of the last judged wave, at <c>modules/sets/held.json</c>. The one file there that is replaced:
/// it is a REPORT, no boot and no wave decides anything from it, and a reader drops a row the current set no
/// longer confirms.
/// </summary>
internal static class ModuleHoldStore
{
    // Not named like a set record, so ModuleSetStore reads and prunes past it.
    private const string FileName = "held.json";

    /// <summary>The recorded holds; empty when there are none or the file could not be read (reported).</summary>
    internal static ImmutableList<ModuleHold> Read(string baseDirectory, Action<string>? onWarn = null) =>
        ModuleSetReportFile.Read<ModuleHold>(baseDirectory, FileName, "held modules", onWarn);

    /// <summary>Records what is held now. A build that was already held keeps its start.</summary>
    internal static void Write(string baseDirectory, ImmutableList<ModuleHold> holds, Action<string>? onWarn = null)
    {
        var before = Read(baseDirectory, onWarn);
        ModuleSetReportFile.Write(baseDirectory, FileName, "held modules", before,
            [.. holds.OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase)
                .Select(h => before.FirstOrDefault(b => string.Equals(b.Name, h.Name, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(b.Generation, h.Generation, StringComparison.Ordinal)) is { } known
                    ? h with { Since = known.Since } : h)],
            onWarn);
    }

    private sealed record Reason(ModuleHoldKind Kind, string By, string? Needs);

    /// <summary>The holds of one planned wave.</summary>
    internal static ImmutableList<ModuleHold> Of(
        ModuleSetPlan plan, IReadOnlyList<PackageManifest> installed, ModuleActivationList landed,
        IReadOnlyList<UnmetDependencyFloor> unmet, IReadOnlySet<string> uncleared, Func<string, string, string?> versionOf, DateTimeOffset now)
    {
        var wave = ModuleSetStore.GenerationsOf(landed);
        return
        [
            .. from module in plan.Held
               let generation = wave.GetValueOrDefault(module)
               where generation is not null
                     && !string.Equals(generation, plan.Generations.GetValueOrDefault(module), StringComparison.Ordinal)
               let own = unmet.FirstOrDefault(u => string.Equals(u.DependentModule, module, StringComparison.OrdinalIgnoreCase))
               let running = plan.ForRunning.FirstOrDefault(k => string.Equals(k.Module, module, StringComparison.OrdinalIgnoreCase))
               let reason = own is not null ? new Reason(ModuleHoldKind.Requirement, own.Dependency, own.Requirement)
                   : running is not null ? new Reason(ModuleHoldKind.NeededByRunningPackage, running.Dependent, running.Requirement)
                   : uncleared.Contains(module) ? new Reason(ModuleHoldKind.NotCleared, installed.FirstOrDefault(p =>
                       string.Equals(p.Module, module, StringComparison.OrdinalIgnoreCase))?.Id ?? module, null)
                   : new Reason(ModuleHoldKind.RequiresHeldPackage, plan.HeldThrough.GetValueOrDefault(module) ?? module, null)
               select new ModuleHold(module,
                   landed.Entries.FirstOrDefault(e => e.Enabled && string.Equals(e.Name, module, StringComparison.OrdinalIgnoreCase))?.PackagePath,
                   reason.Kind, generation, versionOf(module, generation),
                   plan.Generations.TryGetValue(module, out var stays) ? versionOf(module, stays) : null,
                   reason.By, reason.Needs, now)
        ];
    }
}

/// <summary>
/// An installed package WITHOUT a module whose requirement the landed modules do not meet (#10374). No module
/// is held for it, so no <see cref="ModuleHold"/> names it, although its content runs without what it needs.
/// </summary>
/// <param name="Package">The package.</param>
/// <param name="Requirement">The requirement as declared.</param>
/// <param name="Module">The module it requires.</param>
/// <param name="LoadedVersion">The landed version of that module.</param>
/// <param name="IsWait">True when it waits for an update pass or a platform roll, false when somebody has to act now.</param>
/// <param name="Reason">Both packages, both versions, and what ends it.</param>
/// <param name="Since">When this requirement was first unmet by this version (UTC).</param>
public sealed record UnmetRequirement(
    string Package, string Requirement, string Module, string LoadedVersion, bool IsWait, string Reason, DateTimeOffset Since)
{
    /// <summary>The one sentence for it.</summary>
    /// <returns>The sentence.</returns>
    public string Describe() =>
        $"{(IsWait ? "waiting" : "needs somebody to act")} since {Since.UtcDateTime:yyyy-MM-dd HH:mm}Z: {Reason}";
}

/// <summary>The unmet requirements of the last judged wave, at <c>modules/sets/unmet.json</c>: a report like
/// <see cref="ModuleHoldStore"/>, which no boot and no wave decides anything from.</summary>
internal static class UnmetRequirementStore
{
    private const string FileName = "unmet.json";
    private const string What = "unmet requirements";

    internal static ImmutableList<UnmetRequirement> Read(string baseDirectory, Action<string>? onWarn = null) =>
        ModuleSetReportFile.Read<UnmetRequirement>(baseDirectory, FileName, What, onWarn);

    /// <summary>The floors a held module does not already report.</summary>
    internal static ImmutableList<UnmetRequirement> Of(IEnumerable<UnmetDependencyFloor> unmet, DateTimeOffset now) =>
    [
        .. from floor in unmet
           where string.IsNullOrWhiteSpace(floor.DependentModule)
           select new UnmetRequirement(floor.Dependent, floor.Requirement, floor.Module, floor.LoadedVersion,
               floor.IsWait, floor.Describe(), now)
    ];

    internal static void Write(string baseDirectory, ImmutableList<UnmetRequirement> unmet, Action<string>? onWarn = null)
    {
        var before = Read(baseDirectory, onWarn);
        ModuleSetReportFile.Write(baseDirectory, FileName, What, before,
            [.. unmet.OrderBy(u => u.Package, StringComparer.Ordinal).ThenBy(u => u.Requirement, StringComparer.Ordinal)
                .Select(u => before.FirstOrDefault(b => u with { IsWait = b.IsWait, Reason = b.Reason, Since = b.Since } == b) is { } known
                    ? u with { Since = known.Since } : u)],
            onWarn);
    }
}

/// <summary>One report file beside the module sets: replaced whole, written only when something changed, and
/// never a reason to fail a wave.</summary>
internal static class ModuleSetReportFile
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static ImmutableList<T> Read<T>(string baseDirectory, string fileName, string what, Action<string>? onWarn)
    {
        try
        {
            var path = Path.Combine(ModuleSetStore.SetsDirectory(baseDirectory), fileName);
            return File.Exists(path) && Utils.LockFreeRead.ReadText(path) is { } text
                ? JsonSerializer.Deserialize<ImmutableList<T>>(text, Json) ?? []
                : [];
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            onWarn?.Invoke($"The {what} could not be read ({ex.GetType().Name}: {ex.Message}); "
                + "no surface shows them until the next wave records them again.");
            return [];
        }
    }

    internal static void Write<T>(string baseDirectory, string fileName, string what,
        ImmutableList<T> before, ImmutableList<T> now, Action<string>? onWarn)
    {
        if (now.SequenceEqual(before))
            return;
        var path = Path.Combine(ModuleSetStore.SetsDirectory(baseDirectory), fileName);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(ModuleSetStore.SetsDirectory(baseDirectory));
            File.WriteAllText(temp, JsonSerializer.Serialize(now, Json));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            onWarn?.Invoke($"The {what} could not be recorded ({ex.GetType().Name}: {ex.Message}); "
                + "the surfaces show the earlier ones where they still apply.");
            try { File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* a stray temp file is harmless */ }
        }
    }
}
