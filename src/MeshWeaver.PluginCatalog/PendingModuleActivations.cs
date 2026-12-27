using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using MeshWeaver.Mesh.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// What this process can say about landed-but-unloaded modules — either an ANSWER, or an explicit
/// admission that it could not determine one.
///
/// <para>🚨 The two are not the same and must never render the same. "Nothing pending" is evidence;
/// "I could not read the activation sidecar" is the absence of evidence, and a surface that shows
/// the second as the first is exactly the gate that cannot run but looks like a gate that
/// passed.</para>
/// </summary>
/// <param name="Pending">The modules landed on the volume but not loaded in this process — a
/// restart activates them.</param>
/// <param name="UndeterminedReason">Why the answer is unknown, or <c>null</c> when it is known.
/// When set, <paramref name="Pending"/> is empty and means nothing.</param>
/// <param name="Unresolvable">🚨 The modules the activation record says are ON but whose landed
/// assemblies are ABSENT (#2093). A restart will NOT load them — boot skips them — so they are
/// deliberately NOT folded into <paramref name="Pending"/>: a "restart required" no restart can
/// clear is the same lie as a green tick over a gate that never ran, and the remedy is different
/// (re-install, not wait).</param>
public sealed record ModuleActivationReport(
    ImmutableList<PendingModuleActivation> Pending,
    string? UndeterminedReason = null,
    ImmutableList<PendingModuleActivation>? Unresolvable = null)
{
    /// <summary>The activated modules whose bytes are gone. Never null.</summary>
    public ImmutableList<PendingModuleActivation> Unresolvable { get; init; } = Unresolvable ?? [];

    /// <summary>
    /// 🚨 The modules that have LANDED on the volume but are in no proposed module set (#3395) —
    /// a landing wave that has not completed. A restart does NOT activate them, because boot loads
    /// the mesh's set and they are not in it, so they are a THIRD state and never folded into
    /// <see cref="Pending"/>.
    ///
    /// <para>Two causes, one report. While a wave is running this is the wave's own progress and
    /// clears when it proposes, in seconds. A wave that DIED leaves it standing — and that is the
    /// honest failure: the module's bytes are on the volume and it is running on NO replica, said
    /// out loud, instead of the old behaviour where it silently ran on whichever pods happened to
    /// boot after its own landing and not on the others.</para>
    ///
    /// <para>An init-only property rather than a fourth positional parameter: replacing
    /// the constructor signature is what <see cref="MissingMethodException"/>-aborts a host
    /// compiled against the previous platform — the same rule the
    /// <see cref="ModuleActivationStatus"/> overloads follow.</para>
    /// </summary>
    public ImmutableList<PendingModuleActivation> Deferred { get; init; } = [];

    /// <summary>
    /// 🚨 The modules this process REFUSED TO LOAD because their bytes are linked against a
    /// platform it is not running (#3538) — a FOURTH state, and again not folded into
    /// <see cref="Pending"/> for the same reason as the other two: a restart re-runs the same
    /// measurement and reaches the same verdict, so "restart required" would be a prompt no
    /// restart can clear.
    ///
    /// <para>The remedy is different again, and it is the only one of the four that is not the
    /// operator's: this module becomes loadable when the PLATFORM updates, and the platform update
    /// is itself a restart. Until then the module contributes nothing and says so — which is the
    /// whole point, because the alternative that shipped was contributing a
    /// <c>TypeLoadException</c> to every render that touched it.</para>
    ///
    /// <para>An init-only property rather than a positional parameter — replacing a public
    /// record's constructor signature is what <see cref="MissingMethodException"/>-aborts a host
    /// compiled against the previous platform.</para>
    /// </summary>
    public ImmutableList<PendingModuleActivation> Quarantined { get; init; } = [];

    /// <summary>True when the state is KNOWN and a module was refused as unloadable against this
    /// platform build.</summary>
    public bool HasQuarantined => !IsUndetermined && !Quarantined.IsEmpty;

    /// <summary>
    /// 🚨 The declared-floor ADVISORIES (#3648): every enabled module the mesh's set activates whose
    /// recorded <c>minMeshVersion</c> ranks above the running platform, loaded or not. NOT a fifth
    /// state — none of these is held, skipped or refused on the string; each is pending,
    /// quarantined or running exactly as the other lists say, and this list merely adds what the
    /// module CLAIMS, so a status row can read "declares platform ≥ X; running Y". Maintainer
    /// directive 2026-09-07: whether a module loads is measured (the link probe →
    /// <see cref="Quarantined"/>), never declared. Init-only, for the same binary-compatibility
    /// reason as the properties above.
    /// </summary>
    public ImmutableList<ModuleFloorAdvisory> FloorAdvisories { get; init; } = [];

    /// <summary>True when the state is KNOWN and at least one module declares a floor above the
    /// running platform.</summary>
    public bool HasFloorAdvisories => !IsUndetermined && !FloorAdvisories.IsEmpty;

    /// <summary>
    /// 🚨 The modules that RUN THEIR PREVIOUS GENERATION here because the one the mesh's set
    /// activates does not load on this platform (#3649) — a FIFTH state, and the first one that
    /// is not a fault: the module is present and working, one version behind. Not folded into
    /// <see cref="Pending"/> (a restart re-runs the same measurement and falls back again, so
    /// "restart required" would be a prompt no restart clears) and not into
    /// <see cref="Quarantined"/> (that one contributes nothing; this one contributes everything
    /// its previous version did). Each row names both generations and why. Init-only, for the
    /// same binary-compatibility reason as the properties above.
    /// </summary>
    public ImmutableList<ModuleFallback> Fallbacks { get; init; } = [];

    /// <summary>
    /// 🚨 #4083 — the modules whose LAST LANDING WAS REFUSED here: the bytes could not bind on
    /// this platform (a higher assembly version than the platform provides, a missing type), so
    /// nothing landed and the previous generation — or nothing — keeps serving. Before this row
    /// the only trace was a warning in a pod log. Derived from the per-module refusal marker
    /// (<see cref="ModuleActivationSidecar.RefusedLanding"/>), which the refusing landing writes
    /// and the next landing that lands anything clears. Init-only, for the same
    /// binary-compatibility reason as the rows above.
    /// </summary>
    public ImmutableList<ModuleRefusal> Refused { get; init; } = [];

    /// <summary>Whether anything was refused at landing.</summary>
    public bool HasRefused => !IsUndetermined && !Refused.IsEmpty;

    /// <summary>
    /// 🚨 The modules this instance's PLAN keeps it from installing (#4097): the registry
    /// declared their packages in the default set and refused them by tier, and the default
    /// install recorded the typed verdict on the activation record. Not pending (nothing landed),
    /// not refused-at-landing (nothing was fetched) — a state whose remedy is the instance's plan,
    /// which no restart, landing or platform update changes. Init-only, for binary compatibility.
    /// </summary>
    public ImmutableList<Mesh.Security.PlanTierRefusal> TierRefused { get; init; } = [];

    /// <summary>Whether any module's package is refused by the instance's plan.</summary>
    public bool HasTierRefused => !IsUndetermined && !TierRefused.IsEmpty;

    /// <summary>
    /// 🚨 The landed generations this boot DECLINED in favour of the image's own copy (#4161,
    /// reported as its own state by MeshWeaver#4550) — a SEVENTH state, and the one that was
    /// wearing <see cref="Pending"/>'s clothes.
    ///
    /// <para>A declined entry is enabled, its landed DLL is on the volume, and the process is
    /// running a DIFFERENT copy of that module — which is exactly the shape
    /// <c>ModuleActivationStatus.NotYetLoaded</c> reads as "landed but not yet loaded", so
    /// every surface promised that a restart would activate it. It cannot: the next boot re-runs
    /// the same comparison on the same bytes and declines again. Measured on memex.systemorph.com
    /// 2026-09-16 — eight modules named on <c>/health</c> as pending, a restart at 21:17Z, and all
    /// eight still named at 21:33Z on the new pods. Two operators restarted the deployment for
    /// nothing.</para>
    ///
    /// <para>Nothing is missing here: the module RUNS, from the copy the image ships, which is the
    /// copy that is correct for this platform by construction. What the row carries is the fact
    /// that the LANDED generation is not the one in effect, and the only thing that changes it —
    /// a build of this module that states an identity this platform also states. Init-only, for
    /// the same binary-compatibility reason as the rows above.</para>
    /// </summary>
    public ImmutableList<ModuleDecline> Declined { get; init; } = [];

    /// <summary>True when the state is KNOWN and a landed generation was declined in favour of the
    /// image's copy.</summary>
    public bool HasDeclined => !IsUndetermined && !Declined.IsEmpty;

    /// <summary>
    /// The decline row for the module the install record at <paramref name="packagePath"/> landed,
    /// or null when its landed generation is the one in effect (or the state is undetermined).
    /// Blank matches nothing — never a wildcard.
    /// </summary>
    public ModuleDecline? DeclineForPackage(string? packagePath) =>
        IsUndetermined || string.IsNullOrWhiteSpace(packagePath)
            ? null
            : Declined.FirstOrDefault(d => string.Equals(
                d.PackagePath?.Trim('/'), packagePath.Trim('/'), StringComparison.OrdinalIgnoreCase));

    /// <summary>The refusal row for the module the install record at <paramref name="packagePath"/>
    /// asked to land, or null.</summary>
    public ModuleRefusal? RefusalForPackage(string? packagePath) =>
        IsUndetermined || string.IsNullOrWhiteSpace(packagePath)
            ? null
            : Refused.FirstOrDefault(r => string.Equals(
                r.PackagePath, packagePath, StringComparison.OrdinalIgnoreCase));

    /// <summary>True when the state is KNOWN and a module runs its previous generation.</summary>
    public bool HasFallbacks => !IsUndetermined && !Fallbacks.IsEmpty;

    /// <summary>
    /// The fallback row for the module the install record at <paramref name="packagePath"/>
    /// landed, or null when that module runs the generation the set activates (or the state is
    /// undetermined). Blank matches nothing — never a wildcard.
    /// </summary>
    public ModuleFallback? FallbackForPackage(string? packagePath) =>
        IsUndetermined || string.IsNullOrWhiteSpace(packagePath)
            ? null
            : Fallbacks.FirstOrDefault(f => string.Equals(
                f.PackagePath?.Trim('/'), packagePath.Trim('/'), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The declared-floor advisory for the module the install record at
    /// <paramref name="packagePath"/> landed, or null when it declares none above the running
    /// platform (or the state is undetermined). Blank matches nothing — never a wildcard.
    /// </summary>
    public ModuleFloorAdvisory? FloorAdvisoryForPackage(string? packagePath) =>
        IsUndetermined || string.IsNullOrWhiteSpace(packagePath)
            ? null
            : FloorAdvisories.FirstOrDefault(a => string.Equals(
                a.PackagePath?.Trim('/'), packagePath.Trim('/'), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether the install record at <paramref name="packagePath"/> landed a module this process
    /// refused to load (#3538) — the per-PACKAGE question a package card asks so it can say
    /// "built for a newer platform" instead of a bare "installed" or, worse, a "restart required"
    /// that no restart clears.
    /// </summary>
    /// <param name="packagePath">The install record's mesh path. Blank matches nothing.</param>
    public bool IsQuarantinedForPackage(string? packagePath) =>
        !IsUndetermined && ModuleActivationStatus.IsPendingForPackage(Quarantined, packagePath);

    /// <summary>
    /// The modules whose newest landed build is held back while the mesh stays on the build it runs (#9295).
    /// Not <see cref="Pending"/>: a restart loads the set, and the set names the build that runs. Init-only,
    /// for the same binary-compatibility reason as the rows above.
    /// </summary>
    public ImmutableList<ModuleHold> Held { get; init; } = [];

    /// <summary>True when the state is KNOWN and a landed build is held back.</summary>
    public bool HasHeld => !IsUndetermined && !Held.IsEmpty;

    /// <summary>
    /// The installed packages without a module whose requirement the landed modules do not meet, each with what
    /// ends it (#10374). <see cref="Held"/> cannot name them: no module is held for them. Init-only, for the same
    /// binary-compatibility reason as the rows above.
    /// </summary>
    public ImmutableList<UnmetRequirement> UnmetRequirements { get; init; } = [];

    /// <summary>True when the state is KNOWN and a package without a module has an unmet requirement.</summary>
    public bool HasUnmetRequirements => !IsUndetermined && !UnmetRequirements.IsEmpty;

    /// <summary>One line naming every unmet requirement, those somebody has to act on first.</summary>
    /// <param name="unmet">The requirements.</param>
    /// <param name="maxNamed">How many are named before the line truncates.</param>
    /// <returns>The sentence.</returns>
    public static string DescribeUnmetRequirements(IReadOnlyCollection<UnmetRequirement> unmet, int maxNamed = 10)
    {
        ArgumentNullException.ThrowIfNull(unmet);
        return $"{unmet.Count} package requirement(s) are not met: "
            + string.Join("; ", unmet.OrderBy(u => u.IsWait).ThenBy(u => u.Package, StringComparer.OrdinalIgnoreCase)
                .Take(Math.Max(1, maxNamed)).Select(u => u.Describe()))
            + (unmet.Count > maxNamed ? $"; …(+{unmet.Count - maxNamed})" : string.Empty);
    }

    /// <summary>The hold on the module the install record at <paramref name="packagePath"/> landed, or null.
    /// Blank matches nothing.</summary>
    /// <param name="packagePath">The install record's mesh path.</param>
    /// <returns>The hold, or null.</returns>
    public ModuleHold? HoldForPackage(string? packagePath) =>
        IsUndetermined || string.IsNullOrWhiteSpace(packagePath)
            ? null
            : Held.FirstOrDefault(h => string.Equals(
                h.PackagePath?.Trim('/'), packagePath.Trim('/'), StringComparison.OrdinalIgnoreCase));

    /// <summary>One line naming every held module, by which package, and what ends it.</summary>
    /// <param name="held">The holds.</param>
    /// <param name="maxNamed">How many are named before the line truncates.</param>
    /// <returns>The sentence.</returns>
    public static string DescribeHeld(IReadOnlyCollection<ModuleHold> held, int maxNamed = 10)
    {
        ArgumentNullException.ThrowIfNull(held);
        return $"{held.Count} module build(s) are held back, the build that runs stays and no restart changes that: "
            + string.Join("; ", held.OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase)
                .Take(Math.Max(1, maxNamed)).Select(h => $"{h.Name} {h.Describe()}"))
            + (held.Count > maxNamed ? $"; …(+{held.Count - maxNamed})" : string.Empty);
    }

    /// <summary>
    /// The modules the previous platform major ran on this installation that do not run here yet, with that
    /// major. A major never loads another major's builds, so each one is back when a build for this major has
    /// landed and its set names it. Empty on an installation that never rolled from one major to the next.
    /// </summary>
    public ImmutableSortedSet<string> NotCarriedOver { get; init; } = [];

    /// <summary>The major <see cref="NotCarriedOver"/> compares with, or null.</summary>
    public int? EarlierMajor { get; init; }

    /// <summary>The one line for <see cref="NotCarriedOver"/>, or null when nothing is missing.</summary>
    /// <returns>The sentence, or null.</returns>
    public string? DescribeNotCarriedOver() => NotCarriedOver.IsEmpty ? null
        : $"{NotCarriedOver.Count} module(s) ran here on platform major {EarlierMajor} and do NOT run on this one: "
          + $"{string.Join(", ", NotCarriedOver)}. A major loads only its own builds; each module returns when a "
          + "build for this major has landed and the proposed set names it, unless its package was retired";

    /// <summary>One line naming which module set the mesh is on and whether a replica has booted
    /// onto it yet (<see cref="ModuleSetStore.Describe"/>), or null on a deployment with no set
    /// records. The mesh-level half of the report; <see cref="Pending"/> is the per-pod half.</summary>
    public string? MeshModuleSet { get; init; }

    /// <summary>True when the state is KNOWN and a landing wave has not proposed its set.</summary>
    public bool HasDeferred => !IsUndetermined && !Deferred.IsEmpty;

    /// <summary>True when this process could not establish the activation state at all.</summary>
    public bool IsUndetermined => UndeterminedReason is not null;

    /// <summary>True when the state is KNOWN and something is waiting on a restart.</summary>
    public bool HasPending => !IsUndetermined && !Pending.IsEmpty;

    /// <summary>True when the state is KNOWN and an activated module can never load as it stands.
    /// The FAULT half of the report — a restart does not clear it.</summary>
    public bool HasUnresolvable => !IsUndetermined && !Unresolvable.IsEmpty;

    /// <summary>
    /// Whether the install record at <paramref name="packagePath"/> landed a module that has not
    /// loaded in this process — the per-PACKAGE question a package card asks so it can say "restart
    /// required to finish activating this" instead of a bare "installed" (#1979).
    ///
    /// <para>Lives on the REPORT rather than only on the reader so a surface rendering many cards
    /// answers them all from ONE read of the activation record, instead of re-reading it per card.
    /// <see cref="PendingModuleActivations.IsPendingForPackage"/> is the same rule with the read
    /// attached — one rule, two entry points, so their answers cannot diverge.</para>
    ///
    /// <para>🚨 Returns <c>false</c> when the state is UNDETERMINED, and that is deliberate: this
    /// answers a per-package question whose only honest fallback is "I have nothing to say about
    /// this package". An unreadable activation record is an OPERATOR signal — the health check
    /// reports it, where it is actionable — and putting "restart required" on every package card
    /// because a file would not parse is noise a buyer cannot act on.</para>
    /// </summary>
    /// <param name="packagePath">The install record's mesh path. Blank matches nothing; it is not a
    /// wildcard, so a card with no path to match on cannot inherit another package's restart.</param>
    /// <returns>True when a restart of THIS process would activate a module this package landed.</returns>
    public bool IsPendingForPackage(string? packagePath) =>
        !IsUndetermined && ModuleActivationStatus.IsPendingForPackage(Pending, packagePath);

    /// <summary>The one line every surface renders, so nobody is told two different stories.</summary>
    public string Describe() =>
        UndeterminedReason is { } reason
            ? "module activation state could not be determined — " + reason
            : (HasUnresolvable
                ? ModuleActivationStatus.DescribeUnresolvable(Unresolvable)
                    + (HasPending ? "; " + ModuleActivationStatus.Describe(Pending) : string.Empty)
                : ModuleActivationStatus.Describe(Pending))
              + (HasDeferred ? "; " + DescribeDeferred(Deferred) : string.Empty)
              + (HasHeld ? "; " + DescribeHeld(Held) : string.Empty)
              + (HasUnmetRequirements ? "; " + DescribeUnmetRequirements(UnmetRequirements) : string.Empty)
              + (HasDeclined ? "; " + DescribeDeclined(Declined) : string.Empty)
              + (HasQuarantined ? "; " + DescribeQuarantined(Quarantined) : string.Empty)
              + (HasFallbacks ? "; " + DescribeFallbacks(Fallbacks) : string.Empty)
              + (HasFloorAdvisories ? "; " + DescribeFloorAdvisories(FloorAdvisories) : string.Empty)
              + (HasRefused ? "; " + DescribeRefused(Refused) : string.Empty)
              + (HasTierRefused ? "; " + DescribeTierRefused(TierRefused) : string.Empty)
              + (DescribeNotCarriedOver() is { } missing ? "; " + missing : string.Empty);

    /// <summary>
    /// One human-readable line naming the modules that run their PREVIOUS generation (#3649) or
    /// the IMAGE-SHIPPED baseline (#3735) — one named row per module, "X runs v1.2.3 (gen A);
    /// v1.3.0 (gen B) landed but does not load here: …" / "X runs the image-shipped baseline;
    /// v1.3.0 (gen B) landed but does not load here: …" — kept apart from every other line
    /// because it asks for nothing of the operator:
    /// the module works, and the newest generation starts running by itself when a build of it
    /// that loads here ships or the platform moves.
    /// </summary>
    /// <param name="fallbacks">The fallback rows.</param>
    /// <param name="maxNamed">How many are named before the line truncates.</param>
    public static string DescribeFallbacks(
        IReadOnlyCollection<ModuleFallback> fallbacks, int maxNamed = 10)
    {
        ArgumentNullException.ThrowIfNull(fallbacks);
        if (fallbacks.Count == 0)
            return "no module runs a previous generation";
        var rows = fallbacks
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Select(f => $"{f.Name} {f.Reason}")
            .ToArray();
        return $"{rows.Length} module(s) run a PREVIOUS generation or the image-shipped baseline "
            + "because the one the mesh's set activates does not load on this platform — present "
            + "and working, behind the set; no restart changes that, a build that loads here does: "
            + string.Join("; ", rows.Take(Math.Max(1, maxNamed)))
            + (rows.Length > maxNamed ? $"; …(+{rows.Length - maxNamed})" : string.Empty);
    }

    /// <summary>
    /// 🚨 The sentence for a landed generation the boot DECLINED in favour of the image's own copy
    /// — the one that replaces "a restart activates them" for these modules, because a restart
    /// measures the same bytes and declines again (MeshWeaver#4550).
    ///
    /// <para>It names the remedy that actually clears the state and NOTHING an operator could do
    /// on this pod, deliberately: re-installing lands the same bytes and re-declines, and a
    /// restart re-runs the same comparison. What clears it is a published build of the module
    /// stating an identity this platform also states.</para>
    /// </summary>
    /// <param name="declined">The declined rows.</param>
    /// <param name="maxNamed">How many are named before the line truncates.</param>
    public static string DescribeDeclined(
        IReadOnlyCollection<ModuleDecline> declined, int maxNamed = 10)
    {
        ArgumentNullException.ThrowIfNull(declined);
        if (declined.Count == 0)
            return "no landed module was declined in favour of the image's copy";
        var rows = declined
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .Select(d => $"{d.Name}{(string.IsNullOrWhiteSpace(d.Version) ? "" : $" v{d.Version}")} "
                + $"({d.Generation}): {d.Reason}")
            .ToArray();
        return $"{rows.Length} landed module generation(s) are DECLINED in favour of the copy this "
            + "image ships — the module RUNS, from the image's own copy, and the landed generation "
            + "is not in effect. 🚨 A RESTART DOES NOT CHANGE THIS and neither does re-installing: "
            + "both measure the same bytes and reach the same verdict. It clears when the module is "
            + "published as what each row names — built against this platform build, or (#6044) as a "
            + "release newer than the image's own copy: "
            + string.Join("; ", rows.Take(Math.Max(1, maxNamed)))
            + (rows.Length > maxNamed ? $"; …(+{rows.Length - maxNamed})" : string.Empty);
    }

    /// <summary>The plan-tier sentence for operators (#4097): each refused package with the tier it
    /// needs and the plan the instance is on — <c>⛔ Not installed on this instance: Hosting needs
    /// plan tier enterprise, this instance is on free.</c></summary>
    public static string DescribeTierRefused(IReadOnlyCollection<Mesh.Security.PlanTierRefusal> refused, int maxNamed = 10)
    {
        var named = refused.Take(maxNamed)
            .Select(r => $"{r.Module ?? r.PackageId}: {r.Describe()}");
        return $"{refused.Count} module(s) are refused by this instance's PLAN — the registry "
               + "declares their packages in the default set and does not serve them at this plan; "
               + "no restart, landing or platform update changes that: "
               + string.Join("; ", named)
               + (refused.Count > maxNamed ? $" … +{refused.Count - maxNamed}" : string.Empty);
    }

    /// <summary>The refusal sentence for operators (#4083): each module by name with its status
    /// line — <c>MeshWeaver.AI (1.9.0): held: references YamlDotNet 18.1.0.0, platform provides
    /// 16.3.0.0</c>.</summary>
    public static string DescribeRefused(IReadOnlyCollection<ModuleRefusal> refused, int maxNamed = 10)
    {
        var named = refused.Take(maxNamed)
            .Select(r => $"{r.Name}{(string.IsNullOrWhiteSpace(r.Version) ? "" : $" ({r.Version})")}: {r.Reason}");
        return $"{refused.Count} module(s) REFUSED at landing — nothing of them landed, the previous "
               + "generation (if any) keeps serving, and a restart changes nothing; they install when "
               + "this platform updates: "
               + string.Join("; ", named)
               + (refused.Count > maxNamed ? $" … +{refused.Count - maxNamed}" : string.Empty);
    }

    /// <summary>
    /// One human-readable line naming the modules that DECLARE a platform above the one running
    /// (#3648) — an advisory, kept apart from every other line because it asks for nothing: the
    /// module loads or not on what the link probe measured, and this only says what its author
    /// claimed.
    /// </summary>
    /// <param name="advisories">The declared-floor advisories.</param>
    /// <param name="maxNamed">How many are named before the line truncates.</param>
    public static string DescribeFloorAdvisories(
        IReadOnlyCollection<ModuleFloorAdvisory> advisories, int maxNamed = 10)
    {
        ArgumentNullException.ThrowIfNull(advisories);
        if (advisories.Count == 0)
            return "no module declares a platform above the one running";
        var named = advisories
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .Select(a => $"{a.Name} (≥ {a.DeclaredFloor})")
            .ToArray();
        return $"{named.Length} module(s) declare a platform above the one running "
            + $"({advisories.First().RunningVersion ?? "unknown"}) — advisory only, loadability is "
            + "measured by the link probe, never by the declared floor: "
            + string.Join(", ", named.Take(Math.Max(1, maxNamed)))
            + (named.Length > maxNamed ? $", …(+{named.Length - maxNamed})" : string.Empty);
    }

    /// <summary>
    /// One human-readable line naming the modules this process refused to load because their bytes
    /// need a platform it is not running (#3538) — kept apart from every other line because the
    /// remedy is apart from every other remedy: the PLATFORM has to move.
    /// </summary>
    /// <param name="quarantined">The refused modules.</param>
    /// <param name="maxNamed">How many are named before the line truncates.</param>
    public static string DescribeQuarantined(
        IReadOnlyCollection<PendingModuleActivation> quarantined, int maxNamed = 10)
    {
        ArgumentNullException.ThrowIfNull(quarantined);
        if (quarantined.Count == 0)
            return "no module was refused against this platform build";
        var names = quarantined
            .Select(p => p.Name)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return $"{names.Length} module(s) were REFUSED against this platform build — their bytes "
            + "are linked against a platform this deployment is not running, so they contribute "
            + "nothing and no restart changes that; the platform update that satisfies them is "
            + "itself the restart that loads them: "
            + string.Join(", ", names.Take(maxNamed))
            + (names.Length > maxNamed ? $" (+{names.Length - maxNamed} more)" : string.Empty);
    }

    /// <summary>
    /// One human-readable line naming the modules a landing wave landed but never proposed
    /// (#3395) — kept separate from both other lines because the remedy differs again: nothing an
    /// operator does to THIS pod helps, the wave has to complete.
    /// </summary>
    /// <param name="deferred">The landed-but-unproposed modules.</param>
    /// <param name="maxNamed">How many are named before the line truncates.</param>
    public static string DescribeDeferred(
        IReadOnlyCollection<PendingModuleActivation> deferred, int maxNamed = 10)
    {
        ArgumentNullException.ThrowIfNull(deferred);
        if (deferred.Count == 0)
            return "no module is waiting on a landing wave";
        var names = deferred
            .Select(p => p.Name)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return $"{names.Length} module(s) have landed but are in NO proposed module set — the "
            + "landing wave that brought them has not completed, so they are running on no replica "
            + "and a restart will not change that; the next completed wave activates them: "
            + string.Join(", ", names.Take(Math.Max(1, maxNamed)))
            + (names.Length > maxNamed ? $", …(+{names.Length - maxNamed})" : string.Empty);
    }
}

/// <summary>
/// One landed generation DECLINED in favour of the image's own copy of the same module (#4161 /
/// MeshWeaver#4550) — what landed, what runs instead, and why, so no surface has to say "restart"
/// about a state no restart reaches.
/// </summary>
/// <param name="Name">The module's assembly simple name.</param>
/// <param name="PackagePath">The mesh path of the install record that landed it, when recorded.</param>
/// <param name="Version">The landed package version, when recorded.</param>
/// <param name="Generation">The landed generation directory leaf that is NOT in effect.</param>
/// <param name="StatedIdentity">The framework identity the landed bundle states.</param>
/// <param name="Reason">The comparison, in words
/// (<see cref="ModuleIdentityMatch.Describe(string)"/>).</param>
public sealed record ModuleDecline(
    string Name,
    string? PackagePath,
    string? Version,
    string Generation,
    string? StatedIdentity,
    string Reason);

/// <summary>One module whose last landing was refused here (#4083) — the row the package card
/// and <c>/health</c> render from the refusal marker.</summary>
/// <param name="Name">The module's assembly simple name.</param>
/// <param name="PackagePath">The mesh path of the install record that asked, when recorded.</param>
/// <param name="Version">The refused package version, when known.</param>
/// <param name="Reason">The status line: <c>held: references YamlDotNet 18.1.0.0, platform provides 16.3.0.0</c>.</param>
/// <param name="RefusedAt">When.</param>
/// <param name="Needs">What it needs, as data for a localized line (<c>YamlDotNet 18.1.0.0</c>), or null.</param>
/// <param name="Provides">What this platform provides (<c>16.3.0.0</c>), or null for a type refusal.</param>
public sealed record ModuleRefusal(
    string Name, string? PackagePath, string? Version, string Reason, DateTimeOffset RefusedAt,
    string? Needs, string? Provides);

/// <summary>
/// One module's declared-floor ADVISORY (#3648): what its author claimed about the platform it
/// needs, beside what this deployment runs. Never a state — see
/// <see cref="ModuleActivationReport.FloorAdvisories"/>.
/// </summary>
/// <param name="Name">The module's assembly simple name, as the activation entry records it.</param>
/// <param name="PackagePath">The mesh path of the install record that landed it, when recorded.</param>
/// <param name="DeclaredFloor">The recorded <c>minMeshVersion</c>.</param>
/// <param name="RunningVersion">The platform version this process runs, or null when unstamped.</param>
/// <param name="Reason">The sentence naming both versions
/// (<see cref="ModulePlatformFloor.DeclineReason(string?)"/>'s text).</param>
public sealed record ModuleFloorAdvisory(
    string Name, string? PackagePath, string DeclaredFloor, string? RunningVersion, string Reason);

/// <summary>
/// One module that runs its PREVIOUS generation on this replica (#3649): which generation runs,
/// which one landed and does not load here, and why — the row every status surface renders.
/// </summary>
/// <param name="Name">The module's assembly simple name, as the activation entry records it.</param>
/// <param name="PackagePath">The mesh path of the install record that landed it, when recorded.</param>
/// <param name="Version">The package version of the generation that does NOT load here, when recorded.</param>
/// <param name="Generation">The generation directory leaf that does NOT load here.</param>
/// <param name="PreviousVersion">The package version of the generation that runs, when recorded.</param>
/// <param name="PreviousGeneration">The generation directory leaf that runs.</param>
/// <param name="Reason">The row's sentence (<see cref="MeshWeaver.Mesh.FallbackModule.Describe"/>):
/// "runs v1.2.3 (gen A); v1.3.0 (gen B) landed but does not load here: …".</param>
public sealed record ModuleFallback(
    string Name,
    string? PackagePath,
    string? Version,
    string Generation,
    string? PreviousVersion,
    string PreviousGeneration,
    string Reason);

/// <summary>
/// Reads the restart-as-activation state for THIS process: the persisted activation sidecar
/// compared against the assemblies actually loaded here (#1979).
///
/// <para>This is the seam every surface consults — the operator health check, and (through
/// <c>hub.ServiceProvider</c>) a package card that needs to say "restart required to finish
/// activating this" instead of a bare "installed". One reader, so the numbers cannot
/// disagree.</para>
///
/// <para>A pull-on-demand READER: it starts nothing, subscribes to nothing and writes nothing, so
/// an instance that never asks pays nothing. The read is a single small file, which is why it is
/// plain and synchronous — the same reason <see cref="ModuleActivationSidecar"/> is.</para>
///
/// <para>🚨 <b>The one exception is the PROBE surface</b> (<see cref="ReadProbeInputs"/>), which
/// performs no filesystem call at all — it hands back the last reading this instance TOOK and asks
/// the <see cref="IIoPool"/> for a new one. See that member for why a probe may never do the
/// work.</para>
/// </summary>
public sealed class PendingModuleActivations(string moduleRoot)
{
    /// <summary>Constructs from configuration, resolving this process's landed-module tree once —
    /// its own platform line's (<see cref="ModuleRoot.ResolveLine(IConfiguration?)"/>), never another
    /// major's on the same shared volume.</summary>
    public PendingModuleActivations(IConfiguration? configuration)
        : this(ModuleRoot.ResolveLine(configuration)) { }

    /// <summary>The deployment root whose <c>modules/</c> sidecar is read.</summary>
    public string ModuleRootPath { get; } = moduleRoot;

    /// <summary>
    /// The simple names of modules this process REFUSED to load (#3538) — production passes the
    /// registered <see cref="Mesh.IncompatibleModule"/> set, which is what
    /// <c>MeshBuilder.InstallAssemblies</c> recorded for every module its link probe declined and
    /// every module whose registration threw.
    ///
    /// <para>🚨 Without it such a module reads as PENDING — its assembly is genuinely not loaded —
    /// and the surface promises a restart that re-runs the same measurement and refuses again.
    /// An init-only property, not a constructor parameter: replacing the constructor signature is
    /// a binary break for a host compiled against the previous platform.</para>
    /// </summary>
    public IReadOnlySet<string> QuarantinedModules { get; init; } =
        ImmutableHashSet<string>.Empty.WithComparer(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The modules this process installed from their PREVIOUS generation (#3649) — production
    /// passes the registered <see cref="Mesh.FallbackModule"/> set, which is what
    /// <c>MeshBuilder.InstallModules</c> recorded for every module whose head generation did not
    /// load here and whose previous one did.
    ///
    /// <para>🚨 Without it such a module reads as PENDING: the generation the set activates is
    /// not the one loaded here, which is the update half of "not loaded" (#3395) — and the
    /// surface would promise a restart that re-runs the same measurement and falls back again.
    /// It is pending only when the set has since moved to a generation OTHER than the one the
    /// loader refused, which a restart genuinely tries. Init-only, for binary compatibility.</para>
    /// </summary>
    public IReadOnlyCollection<Mesh.FallbackModule> FallbackModules { get; init; } = [];

    /// <summary>
    /// 🚨 The module names the IMAGE ships its own copy of — the <c>Modules:Assemblies</c> baseline,
    /// which production supplies from the same configuration key the boot loader reads
    /// (<c>MeshBuilderModuleActivation.BaselineModuleNames</c>).
    ///
    /// <para>Without it this reader cannot tell the boot's #4161 DECLINE from an ordinary pending
    /// update, because the two look identical from the volume: an enabled entry whose landed DLL
    /// exists, and a process running another generation. That is why eight declined modules on
    /// memex.systemorph.com were reported as "landed but not yet loaded — a restart activates
    /// them" across two restarts that could never clear them. The names are the SAME input the
    /// decline itself is decided on, not a second opinion about it. Init-only, for the same
    /// binary-compatibility reason as the sets above.</para>
    /// </summary>
    public IReadOnlySet<string> ImageShippedModules { get; init; } =
        ImmutableHashSet<string>.Empty.WithComparer(StringComparer.OrdinalIgnoreCase);

    /// <summary>What the previous platform major ran on this installation
    /// (<see cref="ModuleSetStore.OfEarlierMajor"/>), read once per process. Null where nothing is wired.</summary>
    internal Lazy<(int Major, ImmutableSortedDictionary<string, string> Generations)?>? EarlierMajor { get; init; }

    /// <summary>
    /// Every identity this platform states about itself — the surface identity it compiles content
    /// against and the producer reading a module packer takes off its anchor. Production supplies
    /// both (see <c>PluginCatalogConfigurationExtensions</c>); a test states what its scenario
    /// needs. Empty states nothing and classifies nothing as declined, exactly as the boot rule
    /// decides nothing without a reading.
    /// </summary>
    public IReadOnlyCollection<string> PlatformIdentities { get; init; } = [];

    /// <summary>
    /// What the image's own copy of a module was built as (<see cref="ImageModuleSeed"/>,
    /// MeshWeaver#6044) — the SAME reader the boot decides on, which is why it is the default: a
    /// store copy the boot declines as not newer than the image's copy must not be reported as a
    /// pending update a restart would activate. A test states what its scenario needs.
    /// </summary>
    public Func<string, ImageModuleSeed?> ImageSeedOf { get; init; } = ImageModuleSeed.OfImageCopy;

    /// <summary>
    /// The bounded IO pool every volume reading is TAKEN on, so no probe thread ever walks the
    /// module volume (MeshWeaver#4655). Production passes the mesh-scoped <c>FileSystem</c> pool;
    /// a test that wants the reading on its own terms passes its own, and
    /// <see cref="MeshWeaver.Mesh.Threading.IoPool.Unbounded"/> is the fallback for a host that
    /// registered no pools — it still moves the walk off the calling thread, which is the whole
    /// property.
    /// </summary>
    public IIoPool IoPool { get; init; } = Mesh.Threading.IoPool.Unbounded;

    /// <summary>Diagnostics for a refresh that faulted. Optional: a reader without one is silent,
    /// exactly as it was before, and the fault still reaches <see cref="Refresh"/>'s
    /// subscriber.</summary>
    public ILogger? Logger { get; init; }

    /// <summary>
    /// 🚨 <b>The disk-derived inputs a REQUIRED-modules probe hands
    /// <c>RequiredModuleStatus.Classify</c> — read ONCE per CHANGE of the on-disk activation state,
    /// never once per probe</b> (MeshWeaver#4608, the sibling of #3664).
    ///
    /// <para>#3664 found <see cref="Read()"/> walking the module volume on every startup and
    /// readiness probe and memoised it behind a fingerprint of the module directories. The REQUIRED-modules
    /// probe asks the volume the same three questions — the activation sidecar, one existence
    /// probe per landed DLL, and one per declared entry — and it was left doing all of them per
    /// call, against the same share, for the same reason. Measured on memex.systemorph.com
    /// 2026-09-17, on all three replicas: <b>6.5–10.1 s per probe</b>, against a
    /// <c>startupProbe</c> that waits 5 s. No replica rolled onto the candidate image could ever
    /// record a startup success; each was killed at its three-hour budget and started over.</para>
    ///
    /// <para>This hands out the SAME snapshot <see cref="Read()"/> uses rather than a second one:
    /// a probe that memoised its own copy would be free to disagree with this one about the same
    /// volume, which is the shape every defect in this file has in common. The cheap half — which
    /// assemblies THIS process has loaded — stays the caller's to read fresh per call.</para>
    ///
    /// <para>🚨 <b>And it TAKES no reading — it reads the one this instance already took</b>
    /// (MeshWeaver#4655). Memoising the walk fixed "every probe pays it" and left the two occasions
    /// that decide a rollout still paying it in full: the FIRST probe of a fresh pod — which is the
    /// startup probe, the one whose timeout a container cannot recover from — and the first probe
    /// after anything lands, i.e. exactly when the module lane is doing the thing this check
    /// reports. Both are the same shape: a probe endpoint whose latency is a rollout gate cannot
    /// contain work whose cost is the size of a network volume. So the walk moved to
    /// <see cref="Refresh"/> on <see cref="IoPool"/>, this member performs no filesystem call at
    /// all, and what it returns is a READING with a date rather than an answer computed now.
    /// (<c>Doc/Architecture/AProbeMustAnswerInsideItsOwnTimeout</c>.)</para>
    ///
    /// <para>🚨 <b>Precisely: this MEMBER touches no file, and the two predicates it hands over are
    /// lazy.</b> <see cref="ModuleProbeInputs.ResolvesFromDeployment"/> and
    /// <see cref="ModuleProbeInputs.LandedDllExists"/> are memos forced by whoever calls them —
    /// which is the classifier, on the caller's thread — so a probe still pays one existence probe
    /// per DECLARED ENTRY the first time a snapshot is classified. That cost is a constant of the
    /// deployment's <c>Modules:Required</c> list (a handful of entries), not a function of the
    /// volume, and it is the difference this whole file is about: what moved off the probe is the
    /// part that GROWS.</para>
    ///
    /// <para>🚨 <b>Having taken no reading is NOT a clean reading, and it must never render as
    /// one.</b> Before the first refresh lands this returns <see cref="ModuleProbeInputs.NotRead"/>,
    /// whose image-side resolver is the <see cref="ModuleProbeInputs.VolumeNotRead"/> sentinel:
    /// <c>RequiredModuleStatus.Classify</c> recognises it and answers
    /// <see cref="RequiredModuleState.Unmeasured"/> for every entry its in-process evidence does
    /// not already settle — which <c>RequiredModuleStatus.Absent</c> counts, so a caller that never
    /// heard of the state still REFUSES rather than passes. The alternative — "no activation record
    /// read, therefore nothing is installed" — is a gate that cannot run wearing the colours of one
    /// that ran.</para>
    /// </summary>
    /// <returns>The last reading taken, or <see cref="ModuleProbeInputs.NotRead"/> when none has
    /// been. Never walks the volume; a refresh is requested on <see cref="IoPool"/> either way.</returns>
    public ModuleProbeInputs ReadProbeInputs()
    {
        // Requested FIRST: a probe that finds nothing held is exactly the caller whose next
        // attempt must find something, and the request costs it nothing — the fingerprint check
        // that decides whether a walk is needed at all happens on the pool, inside ReadDisk.
        RequestRefresh();
        var disk = Volatile.Read(ref snapshot);
        if (disk is null)
            return ModuleProbeInputs.NotRead(ModuleRootPath);

        return new ModuleProbeInputs(
            disk.Activation,
            disk.OpenFailure is { } failure
                ? disk.Corruptions.Add(
                    $"the activation sidecar under '{ModuleRootPath}' could not be opened "
                    + $"({failure.GetType().Name}: {failure.Message})")
                : disk.Corruptions,
            disk.ModuleFileResolves,
            disk.LandedDllExists);
    }

    /// <summary>
    /// Takes a reading of the module volume on <see cref="IoPool"/> and holds it for
    /// <see cref="ReadProbeInputs"/>. It is a no-op costing three directory listings when the
    /// fingerprint has not moved, so a caller may ask as often as it likes.
    ///
    /// <para>This is the WORK half of the split this type exists to hold: the work runs here, on a
    /// bounded pool, where nothing has a five-second budget; the probe reads what it produced.</para>
    ///
    /// <para>🚨 <b>EAGER, and every caller shares ONE walk.</b> The reading is a promise-cached
    /// one-shot (<see cref="PromiseSlot{TValue}"/> over <c>IIoPool.RunBlocking</c>, held as an
    /// instance field): a caller arriving while a walk is running JOINS it rather than starting a
    /// second. That is not an optimisation — the host-start reading and the first probes of a
    /// booting pod overlap by construction on exactly the slow volume this type exists to keep off
    /// the probe path, and two concurrent walks there would both pile onto the share AND let the
    /// older snapshot land last. Nothing waits: joining hands back an observable, never a block.
    /// The slot is retired when the walk ENDS, so the next caller takes a fresh reading; a walk
    /// that faulted or that the pool refused outright is evicted by the cache itself, so one
    /// transient failure cannot latch.</para>
    /// </summary>
    /// <returns>An observable that emits once when the reading has been taken — the in-flight one
    /// when a walk is already running.</returns>
    public IObservable<Unit> Refresh() =>
        reading.GetOrCreate(() => IoPool.RunBlocking(token =>
        {
            try
            {
                ReadDisk(token);
                return Unit.Default;
            }
            finally
            {
                // 🚨 Retired from INSIDE the work, not from the observable's terminal: that
                // terminal is per-SUBSCRIBER, so a probe that went away early would retire a walk
                // that is still running and let the next caller start a second one. The work ends
                // exactly once per walk, which is what "one at a time" has to be measured against.
                reading.Invalidate();
            }
        }));

    private readonly PromiseSlot<Unit> reading = new();

    /// <summary>
    /// Asks for a reading and observes nothing but its failure — what a PROBE wants: it is not
    /// waiting for the answer, it is making sure the next probe has one.
    ///
    /// <para>A cancellation is the pool's teardown path rather than a fault (the pool links its own
    /// token into every leaf), so it is recorded at <see cref="LogLevel.Debug"/> — a pod shutdown
    /// must not emit a warning per reader — while anything else stays a warning. Neither is
    /// swallowed into a pass: with no reading, <see cref="ReadProbeInputs"/> answers
    /// <see cref="ModuleProbeInputs.NotRead"/> and the classification REFUSES.</para>
    /// </summary>
    private void RequestRefresh() =>
        Refresh().Subscribe(
            _ => { },
            exception => Logger?.Log(
                exception is OperationCanceledException ? LogLevel.Debug : LogLevel.Warning,
                exception,
                "[ModuleActivation] taking a reading of the module volume under {ModuleRoot} did "
                + "not complete — the probe keeps answering from the reading it has, and the next "
                + "probe asks again.", ModuleRootPath));

    /// <summary>
    /// The current report. Recomputed per call — the state changes underneath a running process
    /// (that is the whole point), so a cached answer would be wrong exactly when it matters.
    /// </summary>
    public ModuleActivationReport Read() => Read(CancellationToken.None);

    /// <summary>
    /// <see cref="Read()"/> from a pooled leaf: <paramref name="cancellationToken"/> is the pool's,
    /// handed to the volume walk (<c>ReadDisk</c>), which checks it before each listing and between
    /// its enumerations. A cancel surfaces as <see cref="OperationCanceledException"/>, never as an
    /// undetermined report — the read did not fail, the process is stopping.
    /// </summary>
    /// <param name="cancellationToken">The pool's token. Required: a pooled caller cannot drop it by
    /// omission.</param>
    public ModuleActivationReport Read(CancellationToken cancellationToken) => Read(
        ModuleActivationStatus.LoadedAssemblyNames(),
        WithCurrentModuleGenerations(ModuleActivationStatus.LoadedModuleGenerations()),
        cancellationToken);

    /// <summary>
    /// The mesh's module registry, when this reader runs inside a mesh (policy
    /// <c>module-live-update-default</c>). Every module it holds runs in its own collectible context,
    /// and after a live swap — or a refused one — the PROCESS can hold two generations of one name
    /// until the old one is collected; the loaded-generation map derived from the AppDomain then
    /// reads that name as ambiguous ("unknown"), which would hide a module that is genuinely pending.
    /// The registry knows which generation SERVES, so for every module it holds its answer wins.
    /// Null = no registry (a bare reader), which keeps the AppDomain-only answer.
    /// </summary>
    public MeshWeaver.Mesh.ModuleContexts? ModuleContexts { get; init; }

    private IReadOnlyDictionary<string, string> WithCurrentModuleGenerations(IReadOnlyDictionary<string, string> fromDomain)
    {
        if (ModuleContexts is not { } contexts)
            return fromDomain;
        var held = contexts.Generations;
        if (held.Count == 0)
            return fromDomain;
        var map = new Dictionary<string, string>(fromDomain, StringComparer.OrdinalIgnoreCase);
        foreach (var generation in held)
            if (Path.GetFileName(Path.GetDirectoryName(generation.Location)) is { Length: > 0 } leaf)
                map[generation.Name] = leaf;
        return map;
    }

    /// <summary>
    /// How many times this instance has actually read the activation state off the volume — the
    /// sidecar, every <c>activation.d/*.json</c>, the set index, and one existence probe per landed
    /// DLL. A measurement for the tests that pin <see cref="Read()"/>'s cost: it climbs by one per
    /// CHANGE of the on-disk state, never per call — except while the last reading FAULTED, which is
    /// never reused, so each refresh takes it again (MeshWeaver#7690).
    /// </summary>
    public int DiskReads => Volatile.Read(ref diskReads);

    private int diskReads;

    // 🚨 #3664 — the report is read on EVERY startup/readiness probe, and every read walked the
    // volume: ModuleActivationSidecar.Read opens activation.json and each activation.d/*.json,
    // ModuleSetStore.Read lists and parses sets/*.json, and the projection then asks
    // File.Exists once per entry in three passes. On memex-cloud's shared Azure Files volume
    // (714 module generations, 33,383 files) that is 8–10 s per probe against a 5 s probe timeout,
    // so a fresh pod NEVER passed its startup probe — image-independent, every rollout stalled.
    //
    // The state this reads changes only when something LANDS or a wave is PROPOSED, and every
    // writer in this assembly lands its file by temp-file + rename INTO one of three directories
    // (modules/, modules/activation.d/, modules/sets/) or creates/deletes a marker there. So the
    // disk-derived half of the report is memoised behind a fingerprint of what those three
    // directories LIST, and only the cheap in-process half — which assemblies THIS process has
    // loaded — is recomputed per call. The snapshot is an immutable record swapped atomically on an
    // instance field: two concurrent probes may compute it twice, both correctly; no lock, no
    // timer, nothing to clear.
    //
    // 🚨 MeshWeaver#6829 — the fingerprint used to be the three directories' OWN last-write times,
    // on the premise that a rename into a directory moves its timestamp "on every filesystem the
    // mesh runs on". The module volume is an Azure Files (SMB) share, where that premise is not a
    // guarantee: a directory's last-write time need not move when a file is created in or renamed
    // into it. When it does not, the snapshot is frozen for the life of the process — a fresh
    // instance read the volume mid-landing (one module landed, set 1 empty), the wave then landed
    // ~33 modules and proposed set 2, and every later reading still said "nothing pending, 1 module
    // in NO proposed set", so the self-updater answered NothingToActivate and the restart that
    // adopts set 2 was never taken. The key is now the directories' LISTINGS — each file's name,
    // length and own last-write time, each subdirectory's name — which is what the reading is
    // actually derived from, and which no filesystem leaves unchanged across a create, rename,
    // replace or delete.
    private DiskSnapshot? snapshot;

    /// <summary>The disk-derived inputs of one report, valid while <see cref="Fingerprint"/> stands.</summary>
    private sealed record DiskSnapshot(
        string? Fingerprint,
        ModuleActivationList? Activation,
        string? Corrupt,
        Exception? OpenFailure,
        ModuleSetIndex Sets,
        ImmutableList<string> SetNotes,
        Func<ModuleActivationEntry, bool> LandedDllExists,
        ImmutableList<string> Corruptions,
        Func<string, bool> ModuleFileResolves,
        int SetFaults = 0)
    {
        /// <summary>True when nothing in this reading faulted — the only reading the fingerprint
        /// may stand in for (MeshWeaver#7690). A set record that could not be read is a fault
        /// (<see cref="SetFaults"/>); a duplicate-proposal NOTICE in <see cref="SetNotes"/> is a
        /// decided outcome and is not.</summary>
        public bool IsWhole => OpenFailure is null && Corrupt is null && Corruptions.IsEmpty && SetFaults == 0;
    }

    /// <summary>
    /// What the three directories every activation writer renames into currently LIST (MeshWeaver#6829):
    /// per directory, every file's name, length and own last-write time, and every subdirectory's
    /// name, in ordinal order. A missing directory reads as its own marker, so the first landing into
    /// it is a change too. Null when a directory could not be listed — a fingerprint that matches
    /// nothing, so the reading is taken (and reports the fault) rather than served from a snapshot
    /// of a volume this process cannot currently see.
    ///
    /// <para>🚨 Deliberately NOT the directories' own last-write times: whether a directory's
    /// timestamp moves when a file is renamed into it is a property of the filesystem, and on an
    /// SMB share it need not — which froze this reader's snapshot for the life of the process.</para>
    ///
    /// <para>🚨 The per-module RECORD directories (<c>activation.d/&lt;Name&gt;/</c>) are listed too,
    /// file by file: <c>ModuleActivationSidecar.Read</c> derives a module's state from the records in
    /// them, and a record lands by a rename INTO that directory, which leaves <c>activation.d/</c>'s own
    /// listing unchanged. A record-only change — an uninstall tombstone whose projection write then
    /// failed — would otherwise be served from the old snapshot for the life of the process. The
    /// module PAYLOAD directories under <c>modules/</c> are deliberately listed by name only: the
    /// reading does not derive from their contents, and walking them would cost a listing per
    /// generation of every module.</para>
    ///
    /// <para><paramref name="token"/> is observed before every listing, nested ones included, so a
    /// teardown does not wait out the rest of a slow share's directories.</para>
    /// </summary>
    internal static string? ListingFingerprint(string baseDirectory, CancellationToken token = default)
    {
        var key = new System.Text.StringBuilder();
        var entries = ModuleActivationSidecar.EntriesDirectory(baseDirectory);
        foreach (var directory in new[]
                 {
                     Path.Combine(baseDirectory, "modules"),
                     entries,
                     ModuleSetStore.SetsDirectory(baseDirectory),
                 })
        {
            try
            {
                AppendListing(key, directory, listRecordDirectories: ReferenceEquals(directory, entries), token);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Not swallowed: a null fingerprint never equals a held snapshot, so the reading is
                // taken and the sidecar/set readers report the same fault through their own channels.
                return null;
            }
        }
        return key.ToString();
    }

    /// <summary>Appends one directory's listing to <paramref name="key"/> (an absent directory
    /// appends its own marker); with <paramref name="listRecordDirectories"/>, each subdirectory's
    /// own files are listed beneath it.</summary>
    private static void AppendListing(
        System.Text.StringBuilder key, string directory, bool listRecordDirectories, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        key.Append('#').Append(directory).Append('\n');
        if (!Directory.Exists(directory))
        {
            key.Append("(absent)\n");
            return;
        }
        foreach (var info in new DirectoryInfo(directory).EnumerateFileSystemInfos()
                     .OrderBy(i => i.Name, StringComparer.Ordinal)
                     .ToArray())
        {
            if (info is FileInfo file)
                key.Append("f:").Append(file.Name).Append('|').Append(file.Length)
                    .Append('|').Append(file.LastWriteTimeUtc.Ticks).Append('\n');
            else
            {
                key.Append("d:").Append(info.Name).Append('\n');
                if (listRecordDirectories)
                    AppendListing(key, info.FullName, listRecordDirectories: false, token);
            }
        }
    }

    /// <summary>
    /// Takes the reading. <paramref name="token"/> is the pool's own — <c>IIoPool</c> links its
    /// teardown cancellation into every leaf — and it is observed BETWEEN the units of volume work,
    /// which is the same granularity the modules GC states for its own pass ("between directories").
    ///
    /// <para>🚨 <b>What that does and does not promise.</b> A teardown arriving between the
    /// fingerprint, the activation sidecar and the set index stops the walk there, so a drain no
    /// longer waits out the whole of a slow share. The token also reaches INSIDE both delegated
    /// walks — <c>ModuleActivationSidecar.ReadFor</c> and <c>ModuleSetStore.ReadObservingToken</c>
    /// check it per listed entry and before each record they open — so a drain arriving during one
    /// stops before the next record read. A single file read already under way runs to its end;
    /// that is the step boundary.</para>
    ///
    /// <para>A reading already gathered is PUBLISHED even when the token fires afterwards: the
    /// volume work is done, the rest is arithmetic, and throwing it away would make the next probe
    /// answer "not measured" for no gain.</para>
    /// </summary>
    /// <param name="token">The pool's cancellation, or <c>default</c> for the pull-on-demand
    /// readers that have no pool leaf to cancel.</param>
    private DiskSnapshot ReadDisk(CancellationToken token = default)
    {
        // ⓪ The fingerprint is volume work too (one listing per directory and per module record
        // directory): it observes the token before each listing, so a cancelled refresh starts none.
        var fingerprint = ListingFingerprint(ModuleRootPath, token);
        var current = snapshot;
        // 🚨 Only a WHOLE reading is reused (MeshWeaver#7690). A record that could not be read —
        // an SMB sharing violation, a throttled or timed-out request — changes nothing the
        // fingerprint lists, so a faulted reading kept behind it went on reporting the module as
        // unreadable until something unrelated landed, and "the next read that sees its records
        // whole restores it" was false for every consumer of this snapshot. A faulted reading is
        // therefore taken again on the next refresh; the cost is a walk per refresh while the
        // volume keeps faulting, off the probe path on IoPool (see Refresh).
        if (current is not null && fingerprint is not null && current.IsWhole
            && string.Equals(current.Fingerprint, fingerprint, StringComparison.Ordinal))
            return current;

        // ① Before the first enumeration — a cancelled walk must not START one.
        token.ThrowIfCancellationRequested();
        Interlocked.Increment(ref diskReads);
        string? corrupt = null;
        var corruptions = ImmutableList.CreateBuilder<string>();
        ModuleActivationList? activation = null;
        Exception? openFailure = null;
        try
        {
            // 🚨 The corruption callback is not optional here. ModuleActivationSidecar.Read
            // swallows an unparseable file into the EMPTY list, so a surface that ignores the
            // callback reports a corrupt sidecar as "nothing pending" — cheerfully, forever. That
            // is the shape this whole cluster of defects has in common.
            //
            // EVERY reason is kept, and `corrupt` still holds the LAST one so this type's own
            // report is byte-identical to what it said before: the required-modules probe names
            // each unreadable file separately (its `unreadable` list), and folding them to one
            // would lose a file name an operator needs.
            activation = ModuleActivationSidecar.ReadFor(ModuleRootPath, reason =>
            {
                corrupt = reason;
                corruptions.Add(reason);
            }, ModuleActivationSidecar.LivePlatform, token);
        }
        // A drain is not an open failure: the cancel escapes, so it is never reported as an
        // unopenable sidecar.
        catch (Exception exception) when (!(exception is OperationCanceledException && token.IsCancellationRequested))
        {
            openFailure = exception;
        }
        // ② Between the two enumerations — the second is a whole directory of set records, and a
        // drain that has already waited out the first must not be made to wait out this one too.
        token.ThrowIfCancellationRequested();
        var setNotes = ImmutableList.CreateBuilder<string>();
        // The loud channel is counted apart from the notices (MeshWeaver#7690, review of #7733): an
        // unreadable proposal or adoption record makes this reading not whole, while a
        // duplicate-proposal notice does not. Both still reach SetNotes, as they always did.
        var setFaults = 0;
        var sets = openFailure is null && corrupt is null
            ? ModuleSetStore.ReadObservingToken(ModuleRootPath, fault =>
            {
                setFaults++;
                setNotes.Add(fault);
            }, setNotes.Add, token)
            : ModuleSetIndex.Empty;
        // 🚨 The record travels WITH the set it was read beside (ModuleActivationList.MeshModuleSet):
        // the required-modules probe classifies off this record alone, and an enabled, landed,
        // not-loaded entry is "a restart activates it" only when the set names it. Without the set
        // the probe promised a restart that boot — which projects onto the set and DEFERS every
        // entry it does not name — then refused to honour.
        if (activation is not null && sets.Proposed is { } proposedSet)
            activation = activation with { MeshModuleSet = proposedSet };
        // One existence probe per landed DLL for the life of this snapshot: the three projection
        // passes below ask about the same entries, and the answer cannot change while the
        // fingerprint stands (a landing renames into activation.d, which moves it).
        //
        // 🚨 Lazy, not a bare bool: ConcurrentDictionary.GetOrAdd guarantees that ONE VALUE is
        // stored, never that the factory runs once — so under concurrent probes a bare bool let the
        // same path be stat-ed several times inside one snapshot, and "asked once per change" was
        // true only by luck. Lazy's default mode is ExecutionAndPublication, so at-most-once is now
        // a property of the type rather than of the timing.
        var landed = new System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<bool>>(StringComparer.Ordinal);
        bool LandedDllExists(ModuleActivationEntry entry) =>
            landed.GetOrAdd(
                ModuleActivationBoot.LandedDllPath(ModuleRootPath, entry),
                path => new Lazy<bool>(() => File.Exists(path))).Value;
        // 🚨 The SECOND per-entry volume question, memoised on the same fingerprint. The
        // required-modules probe asks `File.Exists(MeshBuilder.ResolveModulePath(entry))` for every
        // declared entry on EVERY probe — and the resolution itself probes the image's modules/
        // tree before falling back to the app closure, so one entry costs several metadata round
        // trips. Same Lazy as above, for the same reason.
        //
        // 🚨 The ONE-ARGUMENT overload, deliberately, and this is not an oversight to tidy up:
        // the root-aware overload probes the LANDED tree first, and that is the OTHER predicate's
        // question. RequiredModuleStatus.Classify asks this one first and answers Present — "present
        // on this deployment; it loads at the next restart" — then falls through to the store
        // branches, where LandedDllExists and the activation record produce the far more useful
        // "landed on the volume, not yet loaded", "its landed assembly is ABSENT — the landing did
        // not complete" and the plan-tier refusal. Passing ModuleRootPath here would make the first
        // question swallow all three: every landed module would classify as Present and no operator
        // would ever be told that a landing did not finish. The split is the contract, and this
        // reproduces exactly the resolution the probe (and the boot loader before it) already used.
        var resolved = new System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<bool>>(
            StringComparer.OrdinalIgnoreCase);
        bool ModuleFileResolves(string entry) =>
            resolved.GetOrAdd(
                entry, e => new Lazy<bool>(() => File.Exists(Mesh.MeshBuilder.ResolveModulePath(e)))).Value;
        var fresh = new DiskSnapshot(
            fingerprint, activation, corrupt, openFailure, sets, setNotes.ToImmutable(), LandedDllExists,
            corruptions.ToImmutable(), ModuleFileResolves, setFaults);
        snapshot = fresh;
        return fresh;
    }

    /// <summary>
    /// Testable form: the caller supplies what counts as loaded, BY NAME ONLY.
    ///
    /// <para>🚨 Name-only cannot see an UPDATE (#3395) — a module whose activated generation moved
    /// while an older one stays loaded here has its name in this set and reads as not pending. Kept
    /// so a host compiled against the previous platform keeps working; every live caller should
    /// pass the generation map instead.</para>
    /// </summary>
    /// <param name="loadedAssemblyNames">Assembly SIMPLE names loaded in this process.</param>
    public ModuleActivationReport Read(IReadOnlySet<string> loadedAssemblyNames) =>
        Read(loadedAssemblyNames, ImmutableDictionary<string, string>.Empty);

    /// <summary>
    /// Testable form: the caller supplies what counts as loaded, by name AND by the generation
    /// directory each module was loaded from (#3395).
    /// </summary>
    /// <param name="loadedAssemblyNames">Assembly SIMPLE names loaded in this process.</param>
    /// <param name="loadedModuleGenerations">Module simple name → the generation directory leaf it
    /// was loaded from here; an absent name means "unknown", never "stale".</param>
    public ModuleActivationReport Read(
        IReadOnlySet<string> loadedAssemblyNames,
        IReadOnlyDictionary<string, string> loadedModuleGenerations)
        => Read(loadedAssemblyNames, loadedModuleGenerations, CancellationToken.None);

    /// <summary>The testable form with the pool's token handed to the volume walk.</summary>
    /// <param name="loadedAssemblyNames">Assembly SIMPLE names loaded in this process.</param>
    /// <param name="loadedModuleGenerations">Module simple name → the generation directory leaf it
    /// was loaded from here.</param>
    /// <param name="cancellationToken">The pool's token.</param>
    public ModuleActivationReport Read(
        IReadOnlySet<string> loadedAssemblyNames,
        IReadOnlyDictionary<string, string> loadedModuleGenerations,
        CancellationToken cancellationToken)
    {
        var disk = ReadDisk(cancellationToken);
        if (disk.OpenFailure is { } exception)
            return new ModuleActivationReport(
                [], $"the activation sidecar under '{ModuleRootPath}' could not be opened "
                    + $"({exception.GetType().Name}: {exception.Message})");
        if (disk.Corrupt is not null)
            return new ModuleActivationReport([], disk.Corrupt);
        var activation = disk.Activation!;
        // The SAME existence gate boot applies (see ReadDisk): this report PROMISES that a restart
        // activates what it calls pending, and only the gate boot itself uses can keep that
        // promise. A landed DLL that is gone (#2093) is reported SEPARATELY rather than dropped.
        var LandedDllExists = disk.LandedDllExists;
        var setNotes = disk.SetNotes;
        var sets = disk.Sets;

        var deferred = ImmutableList.CreateBuilder<PendingModuleActivation>();
        var onMeshSet = ModuleActivationBoot.ProjectOntoMeshSet(
            activation,
            sets.Proposed,
            (module, _) => deferred.Add(new PendingModuleActivation(
                module,
                activation.Entries.FirstOrDefault(e =>
                    string.Equals(e.Name, module, StringComparison.OrdinalIgnoreCase))?.PackagePath,
                activation.Entries.FirstOrDefault(e =>
                    string.Equals(e.Name, module, StringComparison.OrdinalIgnoreCase))?.Version)),
            // The same existence check boot passes, so this report describes the set boot would
            // actually load rather than the one on paper.
            LandedDllExists);

        var notYetLoaded = ModuleActivationStatus.NotYetLoaded(
            onMeshSet, loadedAssemblyNames, loadedModuleGenerations,
            ModulePlatformFloor.DeclineReason, LandedDllExists);

        // 🚨 MeshWeaver#4550 — a generation the BOOT declined in favour of the image's own copy
        // (#4161) is not pending either, and this is the state that produced the false promise: its
        // entry is enabled, its landed DLL exists, and the process runs another copy, which is
        // letter-for-letter what "landed but not yet loaded" tests for. The rule is re-applied
        // here from the SAME inputs the boot decided on — the entry's stated identity, what this
        // platform states about itself, and whether the image ships this module — so the report and
        // the boot cannot reach different verdicts about one entry.
        var declined = ImmutableList.CreateBuilder<ModuleDecline>();
        if (ImageShippedModules.Count > 0)
        {
            foreach (var entry in onMeshSet.Entries)
            {
                if (entry is not { Enabled: true } || string.IsNullOrWhiteSpace(entry.Name)
                    || !ImageShippedModules.Contains(entry.Name))
                    continue;
                // 🚨 The SAME order the boot applies: the DLL's existence is decided FIRST, and an
                // entry whose landed bytes are gone is skipped as MISSING before the identity is
                // looked at at all (#2093's state, whose remedy is a re-install). Classifying it
                // here as declined would put one entry in two buckets with two different remedies.
                if (!LandedDllExists(entry))
                    continue;
                var generation = string.IsNullOrWhiteSpace(entry.Directory) ? entry.Name : entry.Directory!;
                if (PlatformIdentities.Count > 0
                    && ModuleFrameworkIdentity.Compare(entry.FrameworkMvid, PlatformIdentities) is
                        { IsNotThisPlatform: true } identity)
                {
                    declined.Add(new ModuleDecline(
                        entry.Name, entry.PackagePath, entry.Version, generation,
                        entry.FrameworkMvid, identity.Describe(entry.FrameworkMvid)));
                    continue;
                }
                // 🚨 MeshWeaver#6044 — the boot's SECOND decline, re-applied from the same inputs
                // (the entry's version and the image's own stamp) so this report cannot call
                // "pending" a store copy the boot will decline in favour of a newer image copy.
                if (ImageModuleSeed.DeclineReason(entry, ImageSeedOf(entry.Name)) is { } olderThanImage)
                    declined.Add(new ModuleDecline(
                        entry.Name, entry.PackagePath, entry.Version, generation,
                        entry.FrameworkMvid, olderThanImage));
            }
        }
        if (declined.Count > 0)
        {
            var declinedNames = declined.Select(d => d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            notYetLoaded = [.. notYetLoaded.Where(p => !declinedNames.Contains(p.Name))];
        }

        // 🚨 #3538 — a module this process REFUSED to load is not pending, it is quarantined. Its
        // assembly is genuinely absent from the loaded set, so the pending derivation above finds
        // it and would promise a restart; a restart re-runs the same measurement on the same bytes
        // and refuses again. Same false-promise rule as a held entry and a missing DLL, one state
        // further on — and the only one whose remedy is a PLATFORM update rather than an operator
        // action.
        ImmutableList<PendingModuleActivation> quarantined = QuarantinedModules.Count == 0
            ? []
            : [.. notYetLoaded.Where(p => QuarantinedModules.Contains(p.Name))];

        // 🚨 #3649 — a module running its PREVIOUS generation is not pending either: its entry on
        // the mesh's set names the generation the loader REFUSED, so a restart measures the same
        // bytes and falls back again. It becomes pending again only when the set moves on to a
        // generation other than the refused one — that is what a restart would genuinely try,
        // and R3 (#3650) is what makes that restart happen. The row is derived from the entry the
        // set activates, so it carries the install record's path for the package card.
        var fallbackRows = ImmutableList.CreateBuilder<ModuleFallback>();
        var settledFallbacks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fallback in FallbackModules)
        {
            var entry = onMeshSet.Entries.FirstOrDefault(e =>
                e.Enabled && string.Equals(e.Name, fallback.Name, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
                continue;
            fallbackRows.Add(new ModuleFallback(
                fallback.Name, entry.PackagePath,
                fallback.Version ?? entry.Version, fallback.Generation,
                fallback.PreviousVersion ?? entry.PreviousVersion, fallback.PreviousGeneration,
                fallback.Describe()));
            if (string.Equals(entry.Directory, fallback.Generation, StringComparison.Ordinal))
                settledFallbacks.Add(fallback.Name);
        }
        if (settledFallbacks.Count > 0)
            notYetLoaded = [.. notYetLoaded.Where(p => !settledFallbacks.Contains(p.Name))];

        // 🚨 #3648 — the declared floor is ADVISORY, so it is a LINE, never a bucket. Every enabled
        // entry the mesh's set activates whose recorded minMeshVersion ranks above the running
        // platform is listed here — loaded or not — so the status row and the health payload can
        // say "declares platform ≥ X; running Y" beside pending/quarantined, never instead of them.
        var floorAdvisories = onMeshSet.Entries
            .Where(entry => entry.Enabled
                && !string.IsNullOrWhiteSpace(entry.Name)
                && !string.IsNullOrWhiteSpace(entry.MinMeshVersion))
            .Select(entry => (Entry: entry, Reason: ModulePlatformFloor.DeclineReason(entry.MinMeshVersion)))
            .Where(pair => pair.Reason is not null)
            .Select(pair => new ModuleFloorAdvisory(
                pair.Entry.Name, pair.Entry.PackagePath, pair.Entry.MinMeshVersion!,
                ModulePlatformFloor.RunningVersion, pair.Reason!))
            .ToImmutableList();

        // An unreadable hold record must not read as "nothing is held".
        var holdNotes = new List<string>();
        return new ModuleActivationReport(
            quarantined.IsEmpty
                ? notYetLoaded
                : [.. notYetLoaded.Where(p => !QuarantinedModules.Contains(p.Name))],
            UndeterminedReason: null,
            ModuleActivationStatus.Unresolvable(
                onMeshSet, loadedAssemblyNames, loadedModuleGenerations,
                ModulePlatformFloor.DeclineReason, LandedDllExists))
        {
            Deferred = deferred.ToImmutable(),
            Declined = declined.ToImmutable(),
            Quarantined = quarantined,
            Fallbacks = fallbackRows.ToImmutable(),
            FloorAdvisories = floorAdvisories,
            // A row counts while the set still names another generation than the one that landed.
            Held = [.. ModuleHoldStore.Read(ModuleRootPath, holdNotes.Add).Where(hold =>
                activation.Entries.Any(e => e.Enabled
                    && string.Equals(e.Name, hold.Name, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(e.Directory, hold.Generation, StringComparison.Ordinal))
                && sets.Proposed is { } set
                && !string.Equals(set.Generations.GetValueOrDefault(hold.Name), hold.Generation, StringComparison.Ordinal))],
            // A row counts while the version it was judged against is still the landed one.
            UnmetRequirements = [.. UnmetRequirementStore.Read(ModuleRootPath, holdNotes.Add).Where(row =>
                activation.Entries.Any(e => e.Enabled
                    && string.Equals(e.Name, row.Module, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(e.Version, row.LoadedVersion, StringComparison.OrdinalIgnoreCase)))],
            EarlierMajor = EarlierMajor?.Value?.Major,
            // An entry disabled here was uninstalled on this major: not missing.
            NotCarriedOver = [.. (EarlierMajor?.Value?.Generations.Keys ?? [])
                .Where(name => !loadedAssemblyNames.Contains(name)
                    && !activation.Entries.Any(e => !e.Enabled && string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)))],
            // #4083 — every module whose last landing was refused, from its own marker; a refused
            // first install has no entry, so the markers are the denominator here, not the list.
            Refused = [.. ModuleActivationSidecar.ReadRefusalsObservingToken(
                    ModuleRootPath, cancellationToken, ModuleActivationSidecar.LivePlatform())
                .Select(pair => new ModuleRefusal(
                    pair.Key, pair.Value.PackagePath, pair.Value.Version, pair.Value.Reason,
                    pair.Value.RefusedAt, pair.Value.Needs, pair.Value.Provides))],
            // #4097 — what the registry refuses this instance's PLAN, from the markers the default
            // install keeps in step with the registry's answer (the same list boot and /health read).
            TierRefused = activation.TierRefusals,
            MeshModuleSet = ModuleSetStore.Describe(sets)
                + (setNotes.Count + holdNotes.Count > 0 ? " — " + string.Join("; ", setNotes.Concat(holdNotes)) : string.Empty),
        };
    }

    /// <summary>
    /// Whether the install record at <paramref name="packagePath"/> landed a module that has not
    /// loaded here.
    ///
    /// <para>🚨 Returns <c>false</c> when the state is UNDETERMINED, and that is deliberate: this
    /// answers a per-package question whose only honest fallback is "I have nothing to say about
    /// this package". The undetermined case is reported by the operator surface, which is where an
    /// unreadable sidecar is actionable — putting "restart required" on every package card because
    /// a file could not be parsed would be noise a buyer cannot act on.</para>
    /// </summary>
    public bool IsPendingForPackage(string? packagePath) => Read().IsPendingForPackage(packagePath);
}
