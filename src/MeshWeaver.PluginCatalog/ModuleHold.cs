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
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static string PathOf(string baseDirectory) =>
        Path.Combine(ModuleSetStore.SetsDirectory(baseDirectory), FileName);

    /// <summary>The recorded holds; empty when there are none or the file could not be read (reported).</summary>
    internal static ImmutableList<ModuleHold> Read(string baseDirectory, Action<string>? onWarn = null)
    {
        try
        {
            var path = PathOf(baseDirectory);
            return File.Exists(path) && Utils.LockFreeRead.ReadText(path) is { } text
                ? JsonSerializer.Deserialize<ImmutableList<ModuleHold>>(text, Json) ?? []
                : [];
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            onWarn?.Invoke($"The held modules could not be read ({ex.GetType().Name}: {ex.Message}); "
                + "no surface shows them until the next wave records them again.");
            return [];
        }
    }

    /// <summary>Records what is held now. A build that was already held keeps its start; the file is only
    /// written when something changed, and a failed write costs the display, never the wave.</summary>
    internal static void Write(string baseDirectory, ImmutableList<ModuleHold> holds, Action<string>? onWarn = null)
    {
        var before = Read(baseDirectory, onWarn);
        var now = holds.OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase)
            .Select(h => before.FirstOrDefault(b => string.Equals(b.Name, h.Name, StringComparison.OrdinalIgnoreCase)
                && string.Equals(b.Generation, h.Generation, StringComparison.Ordinal)) is { } known
                ? h with { Since = known.Since } : h)
            .ToImmutableList();
        if (now.SequenceEqual(before))
            return;
        var path = PathOf(baseDirectory);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(ModuleSetStore.SetsDirectory(baseDirectory));
            File.WriteAllText(temp, JsonSerializer.Serialize(now, Json));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            onWarn?.Invoke($"The held modules could not be recorded ({ex.GetType().Name}: {ex.Message}); "
                + "the surfaces show the earlier ones where they still apply.");
            try { File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* a stray temp file is harmless */ }
        }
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
