using System.Collections.Immutable;
using MeshWeaver.Plugin.Packaging;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// Decides which part of a landed wave the mesh may move to (MeshWeaver#9295): a package whose
/// requirement is not met holds back ITSELF and what depends on it, and everything unrelated is proposed.
///
/// <para>The answer is always a set that is consistent in itself, by three rules applied until nothing
/// changes any more (<see cref="Held"/> only grows, so they end):</para>
/// <list type="number">
///   <item>A module whose own requirement the landed set does not meet keeps the generation the mesh runs.</item>
///   <item>Whatever requires a held package keeps its generation too.</item>
///   <item>What keeps running must WORK with what moves: where a requirement of a held module's RUNNING
///     build, or of a content-only package (its content is live already), is met by the dependency the mesh
///     runs and not by the one that would replace it, that dependency stays back as well. A requirement the
///     running set does not meet either is no reason to hold: moving makes nothing worse there.</item>
/// </list>
///
/// <para>Keeping every module where it is satisfies all three, so there is always an answer and no wave is
/// refused for a floor. It is a pure function of records every replica shares (the activation record, the
/// install records, the newest proposal), and planning again on its own result answers the same set.</para>
/// </summary>
/// <param name="Generations">Module name → the generation to propose.</param>
/// <param name="Held">The modules kept at the generation the mesh runs, or left out when it runs none.</param>
/// <param name="Absent">The held modules left out: the mesh's set names no generation of them.</param>
/// <param name="ForRunning">The dependencies held by rule 3, each with the dependent that needs the running build.</param>
internal sealed record ModuleSetPlan(
    ImmutableSortedDictionary<string, string> Generations,
    ImmutableSortedSet<string> Held,
    ImmutableSortedSet<string> Absent,
    ImmutableList<ModuleSetPlan.HeldForRunning> ForRunning)
{
    /// <summary>One dependency kept back because the build of <paramref name="Dependent"/> that keeps running
    /// requires <paramref name="Requirement"/>, which <paramref name="NewVersion"/> does not meet.</summary>
    internal sealed record HeldForRunning(string Module, string Dependent, string Requirement, string NewVersion);

    /// <summary>Module held by rule 2 → the held package it requires.</summary>
    internal ImmutableSortedDictionary<string, string> HeldThrough { get; init; } =
        ImmutableSortedDictionary.Create<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Plans the set.</summary>
    /// <param name="installed">The install records the wave is judged on.</param>
    /// <param name="landed">The activation record.</param>
    /// <param name="unmet">What the landed set does not meet
    /// (<see cref="ModuleDependencyFloor.UnmetOnLine"/> and <see cref="ModuleDependencyFloor.MissingOnLine"/>).</param>
    /// <param name="newest">The newest proposal — what the mesh runs — or null when there is none.</param>
    /// <param name="line">The platform line of the module tree; null judges every record.</param>
    /// <param name="versionOf">The version of one generation of a module, or null when it is not known.</param>
    /// <param name="shippedWithImage">Whether the image itself carries a module.</param>
    /// <param name="uncleared">The modules the caller may not activate: a build of one that landed is held like a
    /// package whose requirement is not met, and one that is not here at all is missing for what requires it.
    /// One whose running build is the landed one holds nothing.</param>
    internal static ModuleSetPlan Of(
        IReadOnlyList<PackageManifest> installed,
        ModuleActivationList landed,
        IReadOnlyList<UnmetDependencyFloor> unmet,
        ModuleSet? newest,
        int? line,
        Func<string, string, string?> versionOf,
        Func<string, bool> shippedWithImage,
        IReadOnlySet<string>? uncleared = null)
    {
        var ignoreCase = StringComparer.OrdinalIgnoreCase;
        var wave = ModuleSetStore.GenerationsOf(landed);
        var running = RunningOf(landed, newest);
        var records = installed.Where(p => !string.IsNullOrWhiteSpace(p.Id))
            .OrderBy(p => p.Id, StringComparer.Ordinal).ToImmutableList();
        var held = ImmutableSortedSet.Create<string>(ignoreCase);
        var heldPackages = ImmutableHashSet.Create<string>(StringComparer.Ordinal);
        var forRunning = ImmutableList<HeldForRunning>.Empty;
        var heldThrough = ImmutableSortedDictionary.Create<string, string>(ignoreCase);

        // Rule 1.
        foreach (var floor in unmet)
        {
            heldPackages = heldPackages.Add(floor.Dependent);
            if (floor.DependentModule is { Length: > 0 } module && wave.ContainsKey(module))
                held = held.Add(module);
        }
        foreach (var module in (uncleared ?? ImmutableHashSet<string>.Empty).Order(StringComparer.Ordinal))
        {
            if (wave.ContainsKey(module) ? !Moves(module) : shippedWithImage(module))
                continue;
            if (wave.ContainsKey(module))
                held = held.Add(module);
            heldPackages = heldPackages.Union(records
                .Where(r => ignoreCase.Equals(ModuleOf(r) ?? r.Module, module)).Select(r => r.Id));
        }
        if (held.IsEmpty && heldPackages.IsEmpty)
            return Result();

        bool grew;
        do
        {
            grew = false;
            foreach (var record in records)
            {
                var module = ModuleOf(record);
                // Rule 2 — and the requirements chain through a content-only package whose own
                // requirement the planned set does not meet.
                if (!heldPackages.Contains(record.Id))
                {
                    var follows = module is not null
                        ? held.Contains(module) || record.Requires.Any(r => heldPackages.Contains(PackageDependencyGraph.DependencyId(r)))
                        : Requirements(record, record.Requires).Any(r => heldPackages.Contains(r.Dependency)
                            && (Planned(r.Module) is not { } version || ModuleDependencyFloor.Satisfies(r.Range, version) == false));
                    if (follows)
                    {
                        if (module is not null && !held.Contains(module))
                        {
                            held = held.Add(module);
                            heldThrough = heldThrough.SetItem(module,
                                record.Requires.Select(PackageDependencyGraph.DependencyId).First(heldPackages.Contains));
                        }
                        heldPackages = heldPackages.Add(record.Id);
                        grew = true;
                    }
                }
                // Rule 3 — for what keeps running: a held module that runs, and live content.
                if (module is null || (held.Contains(module) && running.ContainsKey(module)))
                    foreach (var need in Requirements(record, RunningRequirements(record, module)))
                    {
                        if (held.Contains(need.Module) || !Moves(need.Module))
                            continue;
                        if (Fits(need.Range, versionOf(need.Module, wave[need.Module]), whenUnknown: need.Range is not null))
                            continue;
                        var before = running.TryGetValue(need.Module, out var generation)
                            ? versionOf(need.Module, generation) : null;
                        var ran = running.ContainsKey(need.Module) || shippedWithImage(need.Module);
                        if (!ran || !Fits(need.Range, before, whenUnknown: true))
                            continue; // it does not work with what runs now either: moving breaks nothing
                        held = held.Add(need.Module);
                        heldPackages = heldPackages.Add(need.Dependency);
                        forRunning = forRunning.Add(new(need.Module, record.Id, need.Text,
                            versionOf(need.Module, wave[need.Module]) ?? "an unknown version"));
                        grew = true;
                    }
            }
        } while (grew);
        return Result();

        string? ModuleOf(PackageManifest record) =>
            // Without a landed, enabled entry nothing of the package loads from a set.
            (ModuleDependencyFloor.LandedModuleOf(record.Id, installed, landed)?.Name ?? record.Module) is { } name
            && wave.ContainsKey(name) ? name : null;

        bool Moves(string module) =>
            wave.TryGetValue(module, out var next)
            && !(running.TryGetValue(module, out var now) && string.Equals(now, next, StringComparison.Ordinal));

        string? Planned(string module) =>
            (held.Contains(module) ? running : wave).TryGetValue(module, out var generation)
                ? Known(module, generation) : null;

        string? Known(string module, string generation) =>
            versionOf(module, generation) is { } version && !string.IsNullOrWhiteSpace(version) ? version : null;

        // What the RUNNING build of a held module requires. The set records it since #9295; for a set
        // written before that, the builds that run together are known to work together, and a later build
        // of the same major serves them (the platform's compatibility rule).
        IEnumerable<string> RunningRequirements(PackageManifest record, string? module)
        {
            if (module is null || !Moves(module))
                return record.Requires;
            if (newest?.Requirements?.TryGetValue(module, out var recorded) == true)
                return recorded;
            return Requirements(record, record.Requires).Select(r =>
                running.TryGetValue(r.Module, out var generation) && versionOf(r.Module, generation) is { } version
                    ? $"{r.Dependency}@^{version}"
                    : r.Dependency + "@" + UnknownRange);
        }

        IEnumerable<(string Dependency, string Module, string? Range, string Text)> Requirements(
            PackageManifest record, IEnumerable<string> requires) =>
            from requirement in requires
            let dependency = PackageDependencyGraph.DependencyId(requirement)
            where dependency.Length > 0
            let entry = ModuleDependencyFloor.LandedModuleOf(dependency, installed, landed)
            where entry is not null && ModuleDependencyFloor.SpeaksAbout(record, entry, line)
            let range = PackageRequirement.RangeOf(requirement)
            select (dependency, entry.Name, range == UnknownRange ? null : range, requirement.Trim());

        // A null range is a requirement nobody recorded: it is not known to be met by anything new.
        static bool Fits(string? range, string? version, bool whenUnknown) =>
            range is null || string.IsNullOrWhiteSpace(version)
                ? whenUnknown
                : ModuleDependencyFloor.Satisfies(range, version) != false;

        ModuleSetPlan Result()
        {
            var generations = wave;
            var absent = ImmutableSortedSet.Create<string>(ignoreCase);
            foreach (var module in held)
            {
                if (running.TryGetValue(module, out var generation))
                    generations = generations.SetItem(module, generation);
                else
                {
                    generations = generations.Remove(module);
                    absent = absent.Add(module);
                }
            }
            return new ModuleSetPlan(generations, held, absent, forRunning) { HeldThrough = heldThrough };
        }
    }

    private const string UnknownRange = "unknown";

    /// <summary>What a boot loads now: the newest proposal, or — on a deployment that never proposed, whose
    /// boots read the activation record itself — the generation a landing displaced.</summary>
    private static ImmutableSortedDictionary<string, string> RunningOf(ModuleActivationList landed, ModuleSet? newest) =>
        newest?.Generations
        ?? landed.Entries
            .SelectMany(e => e is { Enabled: true, PreviousDirectory: { } previous }
                    && !string.IsNullOrWhiteSpace(e.Name) && !string.IsNullOrWhiteSpace(previous)
                ? new[] { (e.Name, Previous: previous) } : [])
            .GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToImmutableSortedDictionary(g => g.Key, g => g.First().Previous, StringComparer.OrdinalIgnoreCase);

    /// <summary>What each proposed module's package requires, for the wave that has to judge it as the
    /// RUNNING build: from the install records for what moves, carried over for what stays.</summary>
    internal ImmutableSortedDictionary<string, ImmutableList<string>> RequirementsOf(
        IReadOnlyList<PackageManifest> installed, ModuleActivationList landed, ModuleSet? newest)
    {
        var wave = ModuleSetStore.GenerationsOf(landed);
        var requirements = ImmutableSortedDictionary.CreateBuilder<string, ImmutableList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (module, generation) in Generations)
        {
            var records = installed.Where(p => string.Equals(
                ModuleDependencyFloor.LandedModuleOf(p.Id, installed, landed)?.Name, module, StringComparison.OrdinalIgnoreCase)).ToList();
            if (records.Count > 0 && string.Equals(wave.GetValueOrDefault(module), generation, StringComparison.Ordinal))
                requirements[module] = [.. records.SelectMany(p => p.Requires).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
            else if (string.Equals(newest?.Generations.GetValueOrDefault(module), generation, StringComparison.Ordinal)
                     && newest?.Requirements?.TryGetValue(module, out var recorded) == true)
                requirements[module] = recorded;
        }
        return requirements.ToImmutable();
    }
}
