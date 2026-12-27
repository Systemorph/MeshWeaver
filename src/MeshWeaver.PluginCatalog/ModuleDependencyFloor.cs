using System.Collections.Immutable;
using System.Reactive.Linq;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Plugin.Packaging;
using Microsoft.Extensions.DependencyInjection;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// 🚨 THE dependency-floor check over a MODULE SET (MeshWeaver#6067): every installed package's
/// declared <see cref="PackageManifest.Requires"/> (<c>AI@^1.20.0</c>) against the version of the
/// dependency's module that the set would actually load.
///
/// <para><b>Why a set needs it.</b> A package's requirement used to be read for ORDERING only
/// (<see cref="PackageDependencyGraph"/>: "the version constraint is NOT resolved"), so nothing
/// anywhere compared it with what loads. Measured 2026-10-04 on the control instance: Hosting
/// requires <c>AI@^1.20.0</c> and its in-mesh sources call an AI 1.20 method, while the AI
/// module that loaded was the 1.19.4 build — every PR review in the fleet then failed with
/// <c>MissingMethodException</c>, and no surface had said the set was inconsistent.</para>
///
/// <para><b>Where it is enforced — the proposal, and only there.</b> A landing wave does not move
/// what the mesh runs; its PROPOSAL does (<c>Doc/Architecture/ModuleSetConvergence</c>). So the
/// check runs when a wave proposes: a package whose requirement is not met holds back itself and what
/// depends on it (<see cref="ModuleSetPlan"/>), the log names both packages and both versions, and the
/// unrelated part of the wave is proposed. Checking at boot instead would have to read
/// install records before the mesh exists; checking per landing would judge a half-landed wave.</para>
///
/// <para><b>What it deliberately does not judge.</b> A requirement whose dependency has no landed
/// module entry here (a content-only package, a module the image ships, a package not installed) —
/// there is no landed version to compare. An INSTALLED package whose module is not here at all is
/// <see cref="MissingOnLine"/>'s question, and the proposal asks both. A range shape it does not
/// parse is reported as unverifiable by <see cref="Satisfies"/> returning null, never as met and
/// never as a refusal. The shapes in use across the fleet are all caret ranges (measured: 115 of
/// 115 <c>requires</c> entries in MeshWeaver.Plugins); <c>~</c>, <c>&gt;=</c>, <c>&gt;</c> and an
/// exact version are understood too.</para>
/// </summary>
public static class ModuleDependencyFloor
{
    /// <summary>How long the install-record read may take before the proposal it gates is refused
    /// (and retried by the next wave). The same budget the catalog's own record reads use.</summary>
    public static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Whether <paramref name="version"/> satisfies <paramref name="range"/>: true / false, or
    /// null when the range is not a shape this understands (unverifiable, never a verdict). An
    /// empty range — a bare <c>AI</c> requirement — is met by any version. Pure.
    /// </summary>
    /// <param name="range">The constraint half of a requirement (<c>^1.20.0</c>), or empty.</param>
    /// <param name="version">The co-loaded dependency's version.</param>
    public static bool? Satisfies(string? range, string version)
        => PackageRequirement.Satisfies(range, version);

    /// <summary>
    /// Every requirement of <paramref name="installed"/> that the set <paramref name="landed"/>
    /// describes does NOT meet: the dependency's module has a landed, enabled entry here whose
    /// version is outside the declared range. Pure; ordered by dependent, then dependency.
    /// Judges the records of this process's own line (<see cref="ModuleRoot.RunningMajor"/>); a
    /// registered <c>RunningPlatformVersionOverride</c> (a test seam) is NOT consulted here, so a test
    /// that pins another line calls <see cref="UnmetOnLine"/> with that line.
    /// </summary>
    /// <param name="installed">The install records (each package's id, module and requirements).</param>
    /// <param name="landed">The activation list the set is derived from.</param>
    public static ImmutableList<UnmetDependencyFloor> Unmet(
        IReadOnlyList<PackageManifest> installed, ModuleActivationList landed)
        => UnmetOnLine(installed, landed, BundleLine.RunningLine(null));

    /// <summary>
    /// <see cref="Unmet"/> for the module tree of platform line <paramref name="line"/>.
    ///
    /// <para>🚨 <b>Only the records of THIS line are judged</b> (policy
    /// <c>major-lines-run-separately</c>). Install records are mesh-wide — every replica of a
    /// deployment reads the same <c>Plugins/*</c> nodes, during a roll from one major to the next
    /// replicas of both lines run against them — while the landed set is per line
    /// (<see cref="ModuleRoot.ResolveLine(Microsoft.Extensions.Configuration.IConfiguration?)"/>).
    /// A record whose declared platform floor (<see cref="PackageManifest.MinMeshVersion"/>) names
    /// another line describes a build this tree does not load, so its requirements say nothing about
    /// this set: a line-3 Chat record requiring <c>AI@^1.51.0</c>, judged against the line-4 tree's
    /// AI 4.0.1, refused every line-4 proposal while nothing in that set was inconsistent. A record
    /// that states no floor is judged — absence of a line is no evidence of another one.</para>
    ///
    /// <para>🚨 <b>…but a record that states no floor is compared only with a dependency build of the
    /// LEGACY line.</b> Stating no floor is what every producer did before the lines split, and a
    /// dependent moves to a later line by raising its floor to it — the same reading
    /// <see cref="BundleLine.Read(string?, string?, string?)"/> gives a build that states nothing. So its
    /// requirement (<c>AI@^1.0.0</c>) speaks about the legacy line's builds and says nothing about a
    /// build that states a later line (its framework identity, else its floor — a fact about the bytes):
    /// a course stating no floor, compared with the line-4 tree's AI 4.0.1 (<c>c004e001</c>), refused
    /// every line-4 proposal, so the first line-4 replica of a deployment carrying that course proposed
    /// an empty set and no module landed afterwards ever activated. Against a dependency build of the
    /// legacy line — or one that states no line either — the record is judged as before.</para>
    /// </summary>
    /// <param name="installed">The install records.</param>
    /// <param name="landed">The activation list of the tree the set is derived from.</param>
    /// <param name="line">That tree's platform line (<see cref="BundleLine.RunningLine"/>); null judges every record.</param>
    public static ImmutableList<UnmetDependencyFloor> UnmetOnLine(
        IReadOnlyList<PackageManifest> installed, ModuleActivationList landed, int? line)
    {
        ArgumentNullException.ThrowIfNull(installed);
        ArgumentNullException.ThrowIfNull(landed);
        var unmet = ImmutableList.CreateBuilder<UnmetDependencyFloor>();
        foreach (var dependent in installed.Where(p => !string.IsNullOrWhiteSpace(p.Id)
                         && OnLine(p, line))
                     .OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase))
        {
            foreach (var requirement in dependent.Requires)
            {
                var dependencyId = PackageDependencyGraph.DependencyId(requirement);
                if (dependencyId.Length == 0)
                    continue;
                if (LandedModuleOf(dependencyId, installed, landed) is not { } entry)
                    continue;
                if (line is not null && !SameLine(dependent, entry))
                    continue;
                var range = PackageRequirement.RangeOf(requirement);
                if (Satisfies(range, entry.Version!) == false)
                    unmet.Add(new UnmetDependencyFloor(
                        dependent.Id, dependent.ReleasedVersion, requirement.Trim(),
                        dependencyId, entry.Name, entry.Version!)
                    {
                        DependentModule = LandedModuleOf(dependent.Id, installed, landed)?.Name,
                    });
            }
        }
        return unmet.ToImmutable();
    }

    /// <summary>
    /// Every requirement whose dependency is ABSENT: the required package is installed here and declares a module, and no
    /// copy of that module is landed or ships with the image. <see cref="UnmetOnLine"/> compares versions and has none to
    /// compare then, so the dependent used to be proposed without the module it links against, and failed at boot. Only a
    /// dependent that lands a module is reported: the proposal holds that module at the generation the mesh runs, and a
    /// content-only dependent has none to hold. A required package without an install record states no module, so nothing
    /// is known about it here. Pure; ordered by dependent.
    /// </summary>
    /// <param name="installed">The install records.</param>
    /// <param name="landed">The activation list of the tree the set is derived from.</param>
    /// <param name="line">That tree's platform line; null judges every record.</param>
    /// <param name="shippedWithImage">Whether the image itself carries a module, by assembly name.</param>
    public static ImmutableList<UnmetDependencyFloor> MissingOnLine(
        IReadOnlyList<PackageManifest> installed, ModuleActivationList landed, int? line, Func<string, bool> shippedWithImage)
    {
        ArgumentNullException.ThrowIfNull(installed);
        ArgumentNullException.ThrowIfNull(landed);
        ArgumentNullException.ThrowIfNull(shippedWithImage);
        return
        [
            .. from dependent in installed.Where(p => !string.IsNullOrWhiteSpace(p.Id) && OnLine(p, line))
                   .OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
               let own = LandedModuleOf(dependent.Id, installed, landed)
               where own is not null
               from requirement in dependent.Requires
               let dependencyId = PackageDependencyGraph.DependencyId(requirement)
               where dependencyId.Length > 0
               let module = installed.FirstOrDefault(p =>
                   string.Equals(p.Id, dependencyId, StringComparison.Ordinal) && OnLine(p, line))?.Module
               where !string.IsNullOrWhiteSpace(module)
                     // an entry without a version is there all the same: only its version is unknown
                     && !landed.Entries.Any(e => e.Enabled && string.Equals(e.Name, module, StringComparison.OrdinalIgnoreCase))
                     && !shippedWithImage(module)
               select new UnmetDependencyFloor(dependent.Id, dependent.ReleasedVersion, requirement.Trim(), dependencyId, module, "")
               {
                   DependentModule = own.Name,
               },
        ];
    }

    /// <summary>
    /// <paramref name="unmet"/>, each saying what ends it when the dependency's own install record says so
    /// (#10142, #10374). A wait is claimed only for a version that MEETS the requirement and that this
    /// installation is already bringing in:
    /// <list type="bullet">
    ///   <item>the record holds it for a newer platform: the roll ends the wait;</item>
    ///   <item>the record holds it for another reason, or for a platform that runs by now (every boot after a
    ///     roll starts there): an update pass ends it;</item>
    ///   <item>the record has it installed and only its module has not landed yet: the registry hands the
    ///     module over separately from the listing.</item>
    /// </list>
    /// The last two need a package that updates by itself. Where it does not, or where it has to be installed
    /// first, somebody has to act, and the floor says who. Anything else is left unexplained: a dependency
    /// that is merely behind may as well be stuck. Pure.
    /// </summary>
    /// <param name="unmet">The unmet floors.</param>
    /// <param name="installed">The install records they were judged on.</param>
    /// <param name="runningPlatform">The running platform version, or null when unknown.</param>
    internal static ImmutableList<UnmetDependencyFloor> WithWhatEndsIt(
        ImmutableList<UnmetDependencyFloor> unmet, IReadOnlyList<PackageManifest> installed, string? runningPlatform) =>
        [.. unmet.Select(floor => installed
            // A record and the manifest about to replace it can both be here: whichever explains the floor.
            .Where(p => string.Equals(p.Id, floor.Dependency, StringComparison.Ordinal))
            .Select(record => Explained(floor, record, runningPlatform))
            .OrderByDescending(e => e.IsWait)
            .FirstOrDefault() ?? floor)];

    private static UnmetDependencyFloor Explained(UnmetDependencyFloor floor, PackageManifest record, string? runningPlatform)
    {
        bool Meets(string? version) =>
            !string.IsNullOrWhiteSpace(version)
            && Satisfies(PackageRequirement.RangeOf(floor.Requirement), version) == true;

        if (floor.NeedsADependentUpdate)
            return floor;
        // The updater holds for a platform before it asks the policy, so a manual package can be held too.
        PackageUpdatePolicy? manual = record.EffectiveUpdatePolicy is var policy && policy != PackageUpdatePolicy.Auto ? policy : null;
        if (PackagePlatformFloorGate.HeldVersionOf(record.HeldUpdate) is { } platformHeld && Meets(platformHeld)
            && PackagePlatformFloorGate.HeldFloorOf(record.HeldUpdate) is { } platform
            && PlatformFloor.Evaluate(platform, runningPlatform).IsHeld)
            return floor with { AwaitedVersion = platformHeld, AwaitedPlatform = platform, ManualPolicy = manual };
        if (manual is not null)
            return floor with { ManualPolicy = manual };
        // Whatever the record holds beside it: a hold is about a LATER version's content, and the module lane
        // reads no hold and does not judge a package that is not installed here.
        if (PackagePlatformFloorGate.RecordVersionOf(record) is { } installed && Meets(installed))
            return floor with
            {
                AwaitedVersion = installed,
                AwaitedUpdate = "is installed, its module has not landed yet and lands with an update pass",
            };
        // Also when the running platform cannot be read: the updater holds nothing then and installs it.
        if (PackageHoldAuthority.HeldVersionOf(record.HeldUpdate) is not { } held || !Meets(held))
            return floor;
        return PackageDependencyFloorGate.IsNotInstalledHold(record.HeldUpdate)
            ? floor with { AwaitedVersion = held, AwaitedInstall = record.HeldUpdate }
            : floor with
            {
                AwaitedVersion = held,
                AwaitedUpdate = PackagePlatformFloorGate.HeldFloorOf(record.HeldUpdate) is { } reached
                                && PlatformFloor.Evaluate(reached, runningPlatform).Kind == PlatformFloorKind.Satisfied
                    ? "waited for a platform that runs here now and is installed by the next update pass"
                    : $"is not installed yet ({record.HeldUpdate})",
            };
    }

    /// <summary>
    /// Whether <paramref name="dependent"/>'s requirements can speak about the dependency build
    /// <paramref name="entry"/>: a dependent that states a floor is already on the tree's line
    /// (<see cref="OnLine"/>); one that states none speaks only about builds of the legacy line, and
    /// <paramref name="entry"/>'s line is the one it states — its framework identity, else its floor,
    /// else the legacy line (<see cref="BundleLine.Read(string?, string?, string?)"/>). Pure.
    /// </summary>
    private static bool SameLine(PackageManifest dependent, ModuleActivationEntry entry) =>
        MeshWeaver.Hosting.PrebuiltAdoptionPolicy.MajorOf(dependent.MinMeshVersion) is not null
        || BundleLine.Read(entry.FrameworkMvid, entry.MinMeshVersion, fallbackIdentity: null).Line == BundleLine.LegacyLine;

    /// <summary>Whether a requirement of <paramref name="dependent"/> says anything about
    /// <paramref name="entry"/> on platform line <paramref name="line"/> — the filter
    /// <see cref="UnmetOnLine"/> applies. Pure.</summary>
    internal static bool SpeaksAbout(PackageManifest dependent, ModuleActivationEntry entry, int? line) =>
        OnLine(dependent, line) && (line is null || SameLine(dependent, entry));

    /// <summary>Whether <paramref name="record"/> belongs to platform line <paramref name="line"/>: its
    /// declared floor's line equals it, or it declares no floor, or the line is unknown. Pure.</summary>
    private static bool OnLine(PackageManifest record, int? line) =>
        line is not { } l
        || MeshWeaver.Hosting.PrebuiltAdoptionPolicy.MajorOf(record.MinMeshVersion) is not { } major
        || BundleLine.LineOf(major) == l;

    /// <summary>
    /// The landed, enabled, versioned activation entry of <paramref name="dependencyId"/>'s module:
    /// through its install record's declared <see cref="PackageManifest.Module"/> first, then
    /// through the entry's own <see cref="ModuleActivationEntry.PackagePath"/>
    /// (<c>&lt;source&gt;/&lt;package&gt;</c>). Null when this deployment lands none.
    /// </summary>
    internal static ModuleActivationEntry? LandedModuleOf(
        string dependencyId, IReadOnlyList<PackageManifest> installed, ModuleActivationList landed)
    {
        static bool Usable(ModuleActivationEntry e) => e.Enabled && !string.IsNullOrWhiteSpace(e.Version);

        var module = installed.FirstOrDefault(p =>
            // Package ids are ordinal (PluginGrantEntry.Matches, PackageDependencyGraph); module
            // (assembly) names below stay case-insensitive like every other assembly-name match.
            string.Equals(p.Id, dependencyId, StringComparison.Ordinal))?.Module;
        if (!string.IsNullOrWhiteSpace(module)
            && landed.Entries.FirstOrDefault(e =>
                string.Equals(e.Name, module, StringComparison.OrdinalIgnoreCase)) is { } byModule
            && Usable(byModule))
            return byModule;
        return landed.Entries.FirstOrDefault(e =>
            Usable(e)
            && e.PackagePath?.Split('/') is { Length: 2 } segments
            && string.Equals(segments[1], dependencyId, StringComparison.Ordinal));
    }

    /// <summary>
    /// This deployment's install records — the requirements the proposal is checked against — read
    /// as the system (a record is not a user's to hide from the check), bounded by
    /// <see cref="ReadBudget"/>. A failed or late read FAULTS, and every proposing caller already
    /// answers a fault by staying on the current set: a set must never be proposed unchecked.
    /// </summary>
    /// <param name="hub">The mesh hub.</param>
    public static IObservable<IReadOnlyList<PackageManifest>> ReadInstalled(IMessageHub hub)
    {
        ArgumentNullException.ThrowIfNull(hub);
        var mesh = hub.ServiceProvider.GetService<IMeshService>();
        var access = hub.ServiceProvider.GetService<AccessService>();
        if (mesh is null)
            return Observable.Return<IReadOnlyList<PackageManifest>>([]);
        IObservable<QueryResultChange<MeshNode>> Query() => mesh.Query<MeshNode>(MeshQueryRequest.FromQuery(
                $"path:{PackageInstaller.InstalledPartition} scope:children nodeType:{PackageInstaller.PackageNodeType}"))
            .Take(1);
        return access.RunAsSystem(Query)
            .Timeout(ReadBudget)
            .Select(change => (IReadOnlyList<PackageManifest>)change.Items
                .Select(n => n.ContentAs<PackageManifest>(hub.JsonSerializerOptions))
                .OfType<PackageManifest>()
                .Where(m => !string.IsNullOrWhiteSpace(m.Id))
                .ToImmutableList());
    }

    /// <summary>
    /// Ends a landing wave the one checked way: reads the install records, then proposes the set
    /// the activation record describes, less what an unmet requirement holds back
    /// (<see cref="ModuleLandingService.ProposeCheckedModuleSet"/>).
    /// Faults when no safe set can be named or the records cannot be read — the callers' existing answer
    /// to a fault is "the mesh stays on its current set, the next wave proposes again".
    /// </summary>
    /// <param name="hub">The mesh hub.</param>
    /// <param name="landing">The landing service.</param>
    public static IObservable<ModuleSet?> ProposeChecked(IMessageHub hub, ModuleLandingService landing)
    {
        ArgumentNullException.ThrowIfNull(landing);
        return ReadInstalled(hub).SelectMany(landing.ProposeCheckedModuleSet);
    }

    /// <summary>
    /// <see cref="ProposeChecked(IMessageHub, ModuleLandingService)"/>, checked against the install
    /// records AND <paramref name="aboutToInstall"/> — packages a wave lands modules for BEFORE their
    /// install records exist (the default install's module phase, policy
    /// <c>default-install-modules-first</c>). Their requirements bind the set exactly as a record's
    /// would: a selected package requiring <c>AI@^2</c> must not let a set loading AI 1.x be written
    /// just because its own record is not there yet. Records and selection are checked TOGETHER: a
    /// requirement either of them states must be met.
    /// </summary>
    /// <param name="hub">The mesh hub.</param>
    /// <param name="landing">The landing service.</param>
    /// <param name="aboutToInstall">The manifests the caller is about to install.</param>
    public static IObservable<ModuleSet?> ProposeChecked(
        IMessageHub hub, ModuleLandingService landing, IReadOnlyList<PackageManifest> aboutToInstall)
    {
        ArgumentNullException.ThrowIfNull(landing);
        ArgumentNullException.ThrowIfNull(aboutToInstall);
        return ProposeHoldingBack(hub, landing, aboutToInstall, ImmutableHashSet<string>.Empty).Select(answer => answer.Set);
    }

    /// <summary>The same, for a pass that may not activate every landed module
    /// (<see cref="ModuleLandingService.ProposeHoldingBack"/>).</summary>
    internal static IObservable<(ModuleSet? Set, ImmutableSortedSet<string> Held)> ProposeHoldingBack(
        IMessageHub hub, ModuleLandingService landing, IReadOnlyList<PackageManifest> aboutToInstall,
        IReadOnlySet<string> uncleared)
    {
        // 🚨 BOTH, never one in place of the other: the record read is an eventually consistent
        // query that may still return a manifest phase 2 has just replaced, and the selection's
        // manifest may not have installed at all (held, failed). Every requirement either states
        // must be met — a stricter check fails closed, and the next wave proposes again.
        return ReadInstalled(hub).SelectMany(installed => landing.ProposeHoldingBack(installed
            .Concat(aboutToInstall.Where(p => !string.IsNullOrWhiteSpace(p.Id)))
            .ToImmutableList(), uncleared));
    }
}

/// <summary>
/// One requirement a module set does not meet (MeshWeaver#6067): <paramref name="Dependent"/>
/// declares <paramref name="Requirement"/>, and the set loads <paramref name="Module"/> at
/// <paramref name="LoadedVersion"/>, outside it.
/// </summary>
/// <param name="Dependent">The package that declares the requirement.</param>
/// <param name="DependentVersion">Its installed released version, or null when unrecorded.</param>
/// <param name="Requirement">The requirement as declared (<c>AI@^1.20.0</c>).</param>
/// <param name="Dependency">The required package's id.</param>
/// <param name="Module">The dependency's module (entry-assembly name).</param>
/// <param name="LoadedVersion">The version of that module the set would load; empty when it is not landed at all
/// (<see cref="ModuleDependencyFloor.MissingOnLine"/>).</param>
public sealed record UnmetDependencyFloor(
    string Dependent, string? DependentVersion, string Requirement,
    string Dependency, string Module, string LoadedVersion)
{
    /// <summary>The dependent package's own landed module (entry-assembly name), or null when it
    /// lands none (a content-only package). The module a proposal HOLDS BACK while this floor is
    /// unmet (<see cref="ModuleLandingService.ProposeCheckedModuleSet"/>).</summary>
    public string? DependentModule { get; init; }

    /// <summary>The platform version this floor waits for, or null when it is not known to wait for one
    /// (<see cref="ModuleDependencyFloor.WithWhatEndsIt"/>).</summary>
    public string? AwaitedPlatform { get; init; }

    /// <summary>The dependency's version that meets the floor and is awaited.</summary>
    public string? AwaitedVersion { get; init; }

    /// <summary>Why <see cref="AwaitedVersion"/> is not in the set yet when an update pass brings it in without
    /// a newer platform, or null (#10374).</summary>
    public string? AwaitedUpdate { get; init; }

    /// <summary>The hold on <see cref="AwaitedVersion"/> when that version needs a package that is not installed
    /// here, so somebody has to install it, or null (#10379). Not a wait.</summary>
    public string? AwaitedInstall { get; init; }

    /// <summary>The dependency's update policy when it keeps the package from updating by itself, so somebody
    /// has to update it (after the roll, when a platform is awaited); null when it updates by itself.</summary>
    public PackageUpdatePolicy? ManualPolicy { get; init; }

    /// <summary>Whether there is nothing to do now: a version that meets the requirement is known and waits for a
    /// platform roll or an update pass.</summary>
    public bool IsWait => AwaitedPlatform is not null || AwaitedUpdate is not null;

    /// <summary>Whether the loaded dependency is already ABOVE the requirement: no later build of it can meet
    /// the floor, so only an update of the dependent ends the hold.</summary>
    public bool NeedsADependentUpdate =>
        LoadedVersion.Length > 0 && PackageRequirement.IsAbove(PackageRequirement.RangeOf(Requirement), LoadedVersion);

    /// <summary>The one sentence every surface prints for it — both packages, both versions, and what ends it
    /// when that is known.</summary>
    public string Describe() => Finding()
        + (AwaitedPlatform is { } platform
            ? $"; '{Dependency}' {AwaitedVersion} meets it and needs platform ≥ {platform}"
              + (ManualPolicy is { } byHand
                  ? $"; '{Dependency}' does not update by itself (its update policy is {byHand}): update it after the platform roll"
                  : "")
            : AwaitedUpdate is { } update
                ? $"; '{Dependency}' {AwaitedVersion} meets it and {update}"
            : NeedsADependentUpdate
                ? $"; no later '{Dependency}' can meet it, '{Dependent}' itself has to be updated"
            : ManualPolicy is { } policy
                ? $"; '{Dependency}' does not update by itself (its update policy is {policy}): update it to a version that meets it"
            : AwaitedInstall is { } hold
                ? $"; '{Dependency}' {AwaitedVersion} meets it and needs a package that is not installed here ({hold}): "
                  + $"install that package, or uninstall '{Dependent}'"
            : $"; no version of '{Dependency}' that meets it is known here: update '{Dependency}', or uninstall '{Dependent}'");

    private string Finding() =>
        $"'{Dependent}'{(DependentVersion is { Length: > 0 } v ? $" {v}" : "")} requires {Requirement}, "
        + (LoadedVersion.Length == 0
            ? $"but package '{Dependency}' is MISSING its module: no copy of '{Module}' is landed here"
            : $"but this set loads '{Module}' (package '{Dependency}') at {LoadedVersion}, which does "
              + "not satisfy it");
}
