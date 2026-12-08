using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Linq;
using MeshWeaver.Data;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Plugin.Packaging;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// 🚨 <b>A package UPDATE never lands while a package it requires is not installed</b> — the
/// install funnel's rule for a <c>requires</c> entry an update ADDS.
///
/// <para><b>Measured 2026-11-29 on the public instance.</b> Underwriting 4.2.0 added
/// <c>Process</c> to <c>content.requires</c>. The instance had already seeded, so it HELD the newly
/// listed <c>Process</c> (the governed-provision hold in <c>InstanceAutoRegistrationService</c>), and
/// Underwriting — already seeded — was no longer a default-install candidate, so nothing ever pulled
/// the requirement in. The update lane applied Underwriting 4.2.0 anyway; its NodeTypes compiled
/// without <c>Process</c>, failed CS0246 and parked. <see cref="PackageDependencyFloorGate"/> judges
/// a requirement only against a module that is LOADED ("absent means not judged"), and a
/// content-only dependency never is, so a requirement that was simply not installed passed it.</para>
///
/// <para><b>The rule.</b> When an install record exists with a different content hash, every package
/// the candidate requires must have an install record. Those that do not are installed FIRST — leaves
/// before dependents (<see cref="PackageDependencyGraph.InstallClosure"/>) — from the same source,
/// and only then does the update proceed. A requirement the source does not offer, or one whose
/// install fails, HOLDS the update: nothing of the dependent is fetched or written, the installed
/// version keeps serving, the record carries <see cref="PackageManifest.HeldUpdate"/> naming the
/// dependency, and the log says so at Error. A fresh install is not judged here (its callers order
/// the closure), nor is a re-landing of the recorded content, nor a candidate that requires nothing
/// new.</para>
///
/// <para>A hold stamped here clears by itself: the next pass re-enters the funnel, finds the
/// dependency installable (or installed) and applies the update.</para>
///
/// <para>🚨 <b>Under which authority a requirement is installed</b> (<see cref="WhyNotCovered"/>) — the
/// one that admitted the REQUIRING package, never a wider one. A FREE requirement installs with no
/// special permission, as a free package does anywhere. A COMMERCIAL one is installed only under a
/// principal verified PER PACKAGE: the deployment configuration (which covers "a requirement of a
/// package it names", policy <c>deployment-config-authorizes-named-commercial</c>; an update adds it to
/// the admitted set between boots through <see cref="DeploymentConfigAuthority.AdmitRequirementsOf"/>,
/// for a registry's stamped sources only), a governed activity (admits it only when signed for it — a
/// <c>package.provision-set</c> naming it), or a PERSON present at the action (an Update click; the
/// entitlement gate still asks whether they are a Global Admin). A person's standing right RECORDED
/// on the install record (<see cref="PackageManifest.AuthorizedBy"/>) is never carried over to a NEW
/// commercial package unattended, and neither is "nobody": the update holds and asks for one
/// <c>package.provision-set</c> — an instance installs a new package only through a decision taken
/// for that package.</para>
/// </summary>
internal static class PackageRequirementInstallGate
{
    /// <summary>The seams the gate runs on — the mesh's in production, a fake in the pin.</summary>
    /// <param name="ReadRecord">Package id → its install record, or null when none exists. A fault propagates.</param>
    /// <param name="Install">Installs one dependency (create allowed), completing when it has landed.</param>
    /// <param name="Hold">Stamps the hold (candidate, the record it was decided on, the unmet requirement).</param>
    internal sealed record Seams(
        Func<string, IObservable<PackageManifest?>> ReadRecord,
        Func<PackageManifest, IObservable<InstallResult>> Install,
        Func<PackageManifest, PackageManifest, UnmetPackageDependency, IObservable<Unit>> Hold)
    {
        /// <summary>The principal a requirement is installed under — the requiring package's
        /// authorizer (<see cref="WhyNotCovered"/>). Null = nobody.</summary>
        public string? Principal { get; init; }

        /// <summary>Admits commercial requirements of the requiring package into the deployment
        /// configuration's set (<see cref="DeploymentConfigAuthority.AdmitRequirementsOf"/>), when the
        /// production seams may (a registry source, a deployment-config principal), and returns the undo
        /// the gate runs if the update is held after all; null = never.</summary>
        public Func<PackageManifest, IReadOnlyList<PackageManifest>, Action>? AdmitByConfiguration { get; init; }
    }

    /// <summary>
    /// Why <paramref name="principal"/> — the authority that admitted the requiring package — does NOT
    /// cover installing <paramref name="requirement"/> with its update, or null when it may be tried
    /// (the entitlement gate still verifies it at the install). Free: always tried. Commercial: tried
    /// under the deployment configuration or a governed activity (both verified per package), or a
    /// person PRESENT at the action; a person's right recorded on the install record and "nobody" are
    /// not carried over to a new commercial package unattended. Pure.
    /// </summary>
    /// <param name="requirement">The requirement to install.</param>
    /// <param name="principal">The principal it would be installed under.</param>
    /// <param name="personPresent">Whether a person is taking this action now (an Update click —
    /// <see cref="PackageRecordWriteIntent.Person"/>), rather than an unattended lane re-using the
    /// record's stamped principal.</param>
    /// <returns>The reason, or null.</returns>
    internal static string? WhyNotCovered(PackageManifest requirement, string? principal, bool personPresent)
    {
        ArgumentNullException.ThrowIfNull(requirement);
        if (!requirement.IsCommercial()
            || PackageEntitlement.IsDeploymentConfigPrincipal(principal)
            || PackageEntitlement.IsGovernedActivityPrincipal(principal)
            || (personPresent && !string.IsNullOrWhiteSpace(principal)))
            return null;
        return $"'{requirement.Id}' is commercial and the package that requires it was authorized by "
               + (!string.IsNullOrWhiteSpace(principal) ? $"'{principal}'"
                   : personPresent ? "no principal (the action carries no authorizing user)"
                   : "nobody (an unattended install)")
               + " — a standing right is never carried over to a NEW commercial package unattended; provision "
               + $"it through one governed package.provision-set naming '{requirement.Id}' (or a Global Admin "
               + "installs it from the catalog)";
    }

    /// <summary>
    /// Runs <paramref name="proceed"/> once every requirement of <paramref name="pkg"/> is installed,
    /// installing the missing ones first, or holds the update. Cold; emits the install's result, or
    /// an empty result when held.
    /// </summary>
    /// <param name="source">Where the dependencies are listed and fetched from.</param>
    /// <param name="sourceRef">The ref to list at.</param>
    /// <param name="pkg">The candidate update.</param>
    /// <param name="logger">Diagnostics.</param>
    /// <param name="proceed">The update itself.</param>
    /// <param name="seams">The record read / install / hold seams.</param>
    public static IObservable<InstallResult> Ensure(
        IPackageSource source, string sourceRef, PackageManifest pkg, ILogger? logger,
        Func<IObservable<InstallResult>> proceed, Seams seams)
    {
        var direct = pkg.Requires
            .Select(PackageRequirement.DependencyId)
            .Where(id => id.Length > 0 && !string.Equals(id, pkg.Id, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (direct.Count == 0)
            return proceed();

        return seams.ReadRecord(pkg.Id).Take(1).DefaultIfEmpty().SelectMany(record =>
        {
            // A FRESH install (an ANSWERED absence) and a re-landing of the recorded content are not
            // updates: the first is ordered by its caller's closure, the second replaces nothing.
            if (record is null
                || (!string.IsNullOrEmpty(pkg.ModuleVersion)
                    && string.Equals(record.ModuleVersion, pkg.ModuleVersion, StringComparison.Ordinal)))
                return proceed();

            return InstalledAmong(direct, seams).SelectMany(installed =>
            {
                if (direct.All(installed.Contains))
                    return proceed();
                return source.ListPackages(sourceRef).Take(1)
                    .Select(catalog => (Catalog: (IReadOnlyList<PackageManifest>?)catalog, Failure: (string?)null))
                    .Catch((Exception ex) =>
                    {
                        logger?.LogWarning(ex,
                            "Package update: listing the source to resolve the requirements of {Id} failed.", pkg.Id);
                        return Observable.Return((Catalog: (IReadOnlyList<PackageManifest>?)null, Failure: (string?)ex.Message));
                    })
                    // A listing that FAULTED is not a source that does not offer the package: hold with
                    // that truthful reason instead of reading an empty catalog.
                    .SelectMany(listed => listed.Catalog is null
                        ? Held(pkg, record, logger, seams, direct.First(d => !installed.Contains(d)),
                            $"listing the package source failed: {listed.Failure}")
                        : InstallThenProceed(pkg, record, direct, installed, listed.Catalog, logger, proceed, seams));
            });
        });
    }

    private static IObservable<ImmutableHashSet<string>> InstalledAmong(IEnumerable<string> ids, Seams seams) =>
        ids.Select(id => seams.ReadRecord(id).Take(1).DefaultIfEmpty().Select(r => (id, installed: r is not null)))
            .ToObservable().Concat().ToList()
            .Select(all => all.Where(x => x.installed).Select(x => x.id).ToImmutableHashSet(StringComparer.Ordinal));

    private static IObservable<InstallResult> InstallThenProceed(
        PackageManifest pkg, PackageManifest record, List<string> direct, ImmutableHashSet<string> installed,
        IReadOnlyList<PackageManifest> catalog, ILogger? logger, Func<IObservable<InstallResult>> proceed, Seams seams)
    {
        var offered = catalog.Where(p => !p.IsRefused)
            .GroupBy(p => p.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        // Everything reachable from the candidate through the offered catalog, so the transitive
        // requirements of a missing dependency are judged too.
        var reachable = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(direct);
        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            if (!reachable.Add(id) || !offered.TryGetValue(id, out var m))
                continue;
            foreach (var r in m.Requires.Select(PackageRequirement.DependencyId).Where(x => x.Length > 0))
                queue.Enqueue(r);
        }

        return InstalledAmong(reachable.Where(id => !installed.Contains(id)), seams).SelectMany(more =>
        {
            var have = installed.Union(more);
            var unavailable = reachable.Where(id => !have.Contains(id) && !offered.ContainsKey(id))
                .OrderBy(id => id, StringComparer.Ordinal).FirstOrDefault();
            if (unavailable is not null)
                return Held(pkg, record, logger, seams, unavailable,
                    $"the package source does not offer '{unavailable}'");

            IReadOnlyList<PackageManifest> closure;
            try
            {
                closure = PackageDependencyGraph.InstallClosure(pkg, offered.Values.ToList(), have, logger)
                    .Where(p => !string.Equals(p.Id, pkg.Id, StringComparison.Ordinal))
                    .ToList();
            }
            catch (InvalidOperationException ex)
            {
                return Held(pkg, record, logger, seams, direct.FirstOrDefault(d => !have.Contains(d)) ?? direct[0], ex.Message);
            }

            // 🚨 The authority check, BEFORE anything is installed: a commercial requirement the
            // requiring package's authority does not cover holds the whole update, rather than
            // installing the free part of the closure and failing on the rest.
            var personPresent = string.Equals(pkg.WriteIntent, PackageRecordWriteIntent.Person, StringComparison.Ordinal);
            foreach (var dep in closure)
                if (WhyNotCovered(dep, seams.Principal, personPresent) is { } notCovered)
                    return Held(pkg, record, logger, seams, dep.Id, notCovered);
            var commercial = closure.Where(d => d.IsCommercial()).ToList();
            // The admission is UNDONE if the update holds after it (a later requirement failed): a
            // requirement of a version that never landed must not stay authorized until the next boot,
            // where another package's update could install it without a decision taken for it.
            var undoAdmission = commercial.Count > 0 && PackageEntitlement.IsDeploymentConfigPrincipal(seams.Principal)
                ? seams.AdmitByConfiguration?.Invoke(pkg, commercial)
                : null;

            logger?.LogWarning(
                "Package update: {Id} {Version} now requires package(s) this instance has not installed — "
                + "installing [{Missing}] first, leaves before dependents.",
                pkg.Id, pkg.ReleasedVersion ?? pkg.Version ?? pkg.ModuleVersion,
                string.Join(", ", closure.Select(p => p.Id)));

            // Sequential: a dependency completes before its dependent begins (its NodeTypes must
            // exist for the dependent's compile). The first failure stops the chain and HOLDS.
            return closure
                .Select(dep => seams.Install(dep with { WriteIntent = PackageRecordWriteIntent.CreateAllowed })
                    .Catch((Exception ex) => Observable.Throw<InstallResult>(new DependencyInstallFailed(dep.Id, ex))))
                .ToObservable().Concat().ToList()
                .SelectMany(_ => proceed())
                .Catch((DependencyInstallFailed ex) =>
                {
                    undoAdmission?.Invoke();
                    return Held(pkg, record, logger, seams,
                        ex.Dependency, $"installing it failed: {ex.InnerException?.Message}");
                });
        });
    }

    private static IObservable<InstallResult> Held(
        PackageManifest pkg, PackageManifest record, ILogger? logger, Seams seams, string dependency, string why)
    {
        var requirement = pkg.Requires.FirstOrDefault(r => PackageRequirement.DependencyId(r) == dependency)
                          ?? dependency;
        var unmet = new UnmetPackageDependency(requirement.Trim(), dependency, "", "") { NotInstalledBecause = why };
        logger?.Log(
            HoldLogLevel(record, pkg, unmet),
            "Package update: {Id} {Version} is HELD — it requires '{Dependency}', which is not installed on "
            + "this instance and could not be installed with the update: {Why}. The installed version "
            + "keeps serving; the update applies once '{Required}' is installed.",
            pkg.Id, pkg.ReleasedVersion ?? pkg.Version ?? pkg.ModuleVersion, dependency, why, dependency);
        return seams.Hold(pkg, record, unmet).Select(_ => new InstallResult(0, 0));
    }

    /// <summary>
    /// 🚨 The level a requirement hold is said at: <see cref="LogLevel.Error"/> when it is NEW — the
    /// install record does not already carry this exact hold — and <see cref="LogLevel.Information"/>
    /// when the record already names it (<see cref="PackageDependencyFloorGate.HeldSentence"/>, the
    /// same sentence <see cref="PackageDependencyFloorGate.RecordHold"/> stamps and compares).
    ///
    /// <para><b>Measured on the control instance (2026-12-01 → 12-08).</b> One update held on a
    /// requirement the package source does not offer for that instance's plan was re-decided on every
    /// reconcile pass of every replica and said at Error each time: 1,201 identical Error lines in
    /// seven days (~170 a day, three replicas, one pass every ~30 min). The hold itself was right and
    /// already stamped on the record; repeating it at Error buried every other error of that logger
    /// and fed the same fingerprint to instance telemetry over and over. A hold whose sentence
    /// CHANGES (another version, another requirement, another reason) is a new fact and is said at
    /// Error again. Pure.</para>
    /// </summary>
    /// <param name="record">The install record the decision read.</param>
    /// <param name="candidate">The held candidate.</param>
    /// <param name="unmet">The requirement that holds it.</param>
    internal static LogLevel HoldLogLevel(PackageManifest record, PackageManifest candidate, UnmetPackageDependency unmet)
        => string.Equals(record.HeldUpdate, PackageDependencyFloorGate.HeldSentence(candidate, unmet), StringComparison.Ordinal)
            ? LogLevel.Information
            : LogLevel.Error;

    private sealed class DependencyInstallFailed(string dependency, Exception inner)
        : Exception($"installing required package '{dependency}' failed", inner)
    {
        public string Dependency { get; } = dependency;
    }

    /// <summary>The production seams: install records through the mesh's store, the install through
    /// the one orchestrator, the hold through <see cref="PackageDependencyFloorGate.RecordHold"/>.</summary>
    public static Seams For(
        IMessageHub hub, IPackageSource source, string sourceRef, string? authorizingUserId,
        ILogger? logger, IStorageAdapter persistence) => new(
        id => persistence.Read($"{PackageInstaller.InstalledPartition}/{id}", hub.JsonSerializerOptions)
            .Take(1).DefaultIfEmpty()
            .Select(n => n?.ContentAs<PackageManifest>(hub.JsonSerializerOptions)),
        dep => CatalogLayoutAreas.InstallOrUpdate(hub, source, sourceRef, dep, logger, authorizingUserId),
        (candidate, record, unmet) => PackageDependencyFloorGate.RecordHold(hub, candidate, record, unmet, logger))
    {
        Principal = authorizingUserId,
        // 🚨 Only a REGISTRY stamps a package's source at its own boundary; a manifest read straight off
        // a repository authors its own, so it never widens the configuration's authority (the boot
        // install's ProvenanceIsTrusted draws the same line).
        AdmitByConfiguration = source is RegistryPackageSource
                               && hub.ServiceProvider.GetService(typeof(DeploymentConfigAuthority)) is DeploymentConfigAuthority authority
            ? (requiring, requirements) => authority.AdmitRequirementsOf(requiring, requirements)
            : null,
    };
}
