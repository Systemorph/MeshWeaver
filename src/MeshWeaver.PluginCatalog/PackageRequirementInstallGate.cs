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
        Func<PackageManifest, PackageManifest, UnmetPackageDependency, IObservable<Unit>> Hold);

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
                .Catch((DependencyInstallFailed ex) => Held(pkg, record, logger, seams,
                    ex.Dependency, $"installing it failed: {ex.InnerException?.Message}"));
        });
    }

    private static IObservable<InstallResult> Held(
        PackageManifest pkg, PackageManifest record, ILogger? logger, Seams seams, string dependency, string why)
    {
        var requirement = pkg.Requires.FirstOrDefault(r => PackageRequirement.DependencyId(r) == dependency)
                          ?? dependency;
        var unmet = new UnmetPackageDependency(requirement.Trim(), dependency, "", "") { NotInstalledBecause = why };
        logger?.LogError(
            "Package update: {Id} {Version} is HELD — it requires '{Dependency}', which is not installed on "
            + "this instance and could not be installed with the update: {Why}. The installed version "
            + "keeps serving; the update applies once '{Required}' is installed.",
            pkg.Id, pkg.ReleasedVersion ?? pkg.Version ?? pkg.ModuleVersion, dependency, why, dependency);
        return seams.Hold(pkg, record, unmet).Select(_ => new InstallResult(0, 0));
    }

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
        (candidate, record, unmet) => PackageDependencyFloorGate.RecordHold(hub, candidate, record, unmet, logger));
}
