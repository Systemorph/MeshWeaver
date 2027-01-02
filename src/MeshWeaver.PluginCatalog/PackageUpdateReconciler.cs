using System.Reactive;
using System.Reactive.Linq;
using MeshWeaver.Data;
using MeshWeaver.Graph;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Plugin.Packaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// THE decision "this installed module changed — remind, or install it" — in one place, for every
/// path that can learn a module changed.
///
/// <para>There are two such paths and they must never disagree:</para>
/// <list type="bullet">
///   <item><see cref="PluginUpdateWatcher"/> — a plugin repo's CI went green, learned from a
///     <c>BuildCompletion</c> node a GitHub <c>workflow_run</c> webhook wrote. This is the
///     REGISTRY's input: it is the installation that holds the GitHub credential and receives the
///     hooks.</item>
///   <item><see cref="RegistryUpdateReconciler"/> — the packages a registry is serving no longer
///     match what is installed here, learned by READING the registry's own feed. This is the
///     CONSUMER's input, and before it existed a registry-only installation had none at all
///     (Systemorph/MeshWeaver#1318).</item>
/// </list>
///
/// <para><b>A new build is NOT a change, and neither is a new feed read.</b> The gate is content
/// identity per MODULE — <see cref="PackageManifest.ModuleVersion"/>, a hash over the module's
/// sorted (path, file-hash) pairs — compared against the install record's. Equal ⇒ silence: no
/// notification, no fetch. That comparison, and the install that follows it, are deliberately
/// delegated to <see cref="CatalogLayoutAreas.InstallOrUpdate"/>, the very same call the Update
/// button makes.</para>
///
/// <para><b>Reminder by default; unattended on opt-in.</b> A changed module raises a
/// <c>Notification</c> satellite on the install record unless that record opted in
/// (<see cref="PackageManifest.AutoUpdate"/>, stamped at install time from the deployment's
/// <see cref="PluginCatalogOptions.AutoUpdateByDefault"/>). A commercial package is re-authorized
/// against the principal recorded at install time on EVERY unattended apply (#830) — there is no
/// user on a background reaction, so revoking that principal's admin must stop the syncing.</para>
///
/// <para>Reactive throughout, errors are logged rather than thrown: these are background
/// reactions, and one unreachable package must not tear down the pass that serves the rest.</para>
/// </summary>
internal static class PackageUpdateReconciler
{
    /// <summary>
    /// Reconciles every <paramref name="candidates"/> entry that this installation actually has an
    /// install record for. Packages that are not installed here are skipped in silence — a catalog
    /// lists far more than any one instance installs, so that is the common case.
    /// </summary>
    /// <param name="hub">The calling hub.</param>
    /// <param name="source">The source the candidates came from, used to fetch a delta.</param>
    /// <param name="sourceRef">The ref/sha the candidates were listed at.</param>
    /// <param name="candidates">The packages the source is currently serving.</param>
    /// <param name="provenance">One human phrase naming where this reconcile learned its facts,
    /// e.g. <c>"Built from a1b2c3d"</c> or <c>"Served by registry 'memex'"</c>. It ends up in the
    /// reminder a user reads, so it must say something a user can act on.</param>
    /// <param name="logger">Diagnostics.</param>
    /// <param name="binding">🚨 What binds this pass to the install records' origins
    /// (MeshWeaver#6526): a candidate is taken only for a record installed from
    /// <see cref="InstallOriginBinding.Origin"/>, or for a record with no origin that this origin
    /// ADOPTS because no other watched origin lists the package. Null leaves the pass unbound — the
    /// registry lane, whose single configured registry is the consumer's trust root.</param>
    /// <param name="mounted">The install origins this instance's configuration still declares as package
    /// sources (<see cref="PackageSources.DeclaredOrigins"/>). An unbound pass leaves a package installed
    /// from such a source alone, because that source's own pass updates it (MeshWeaver#9447). A bound
    /// pass does not read it.</param>
    /// <returns>Cold observable completing when every candidate has been considered.</returns>
    public static IObservable<Unit> ReconcileInstalled(
        IMessageHub hub,
        IPackageSource source,
        string sourceRef,
        IReadOnlyList<PackageManifest> candidates,
        string provenance,
        ILogger? logger,
        InstallOriginBinding? binding = null,
        IReadOnlySet<string>? mounted = null)
    {
        var storage = hub.ServiceProvider.GetService<IStorageAdapter>();
        if (storage is null || candidates.Count == 0)
            return Observable.Return(Unit.Default);

        var meshService = hub.ServiceProvider.GetRequiredService<IMeshService>();
        var accessService = hub.ServiceProvider.GetRequiredService<AccessService>();

        // 🚨 An install a flag is RETIRING is never updated unattended (MeshWeaver.Plugins#5055): an
        // update applied while phase 1 runs — or by a pass that read the record before phase 1 removed
        // it — would re-write that record. The retirement's actual state, read once per pass
        // (DeclaredDisabledRetirement.IsRetiring); a REFUSED retire leaves the package updatable.
        //
        // SEQUENTIAL (Concat), not a fan-out: each apply writes a partition's worth of nodes and
        // may compile node types. The boot caller runs this on a cold pod, where a parallel
        // fan-out is how you saturate it — the same call InstanceAutoRegistrationService.InstallAll
        // already makes for the identical reason.
        // The repositories the listing names — what tells a source somebody CHOSE (one the registry
        // lists) from one a moved package left behind (SyncSourceFollowsPublication).
        // 🚨 Only a pass that reads the registry's WHOLE listing (unbound) can say "the registry lists
        // that repository for no package"; a bound pass reads one watched repository and never
        // re-points (null).
        IReadOnlySet<string>? listed = binding is null ? SyncSourceFollowsPublication.ListedRepositories(candidates) : null;
        return DeclaredDisabledRetirement.RetiringInstalls(hub, logger)
            .SelectMany(retiring => candidates
                .Select(pkg => ReconcileOne(
                    hub, storage, meshService, accessService, source, sourceRef, pkg, provenance, logger, binding, retiring, listed, mounted))
                .ToObservable()
                .Concat()
                .DefaultIfEmpty(Unit.Default)
                .LastAsync());
    }

    private static IObservable<Unit> ReconcileOne(
        IMessageHub hub,
        IStorageAdapter storage,
        IMeshService meshService,
        AccessService accessService,
        IPackageSource source,
        string sourceRef,
        PackageManifest pkg,
        string provenance,
        ILogger? logger,
        InstallOriginBinding? binding,
        DeclaredDisabledRetirement.RetireState retiring,
        IReadOnlySet<string>? listed,
        IReadOnlySet<string>? mounted)
    {
        var recordPath = $"{PackageInstaller.InstalledPartition}/{pkg.Id}";
        return storage.Read(recordPath, hub.JsonSerializerOptions)
            .Take(1)
            .Select(n => n?.ContentAs<PackageManifest>(hub.JsonSerializerOptions))
            .Catch<PackageManifest?, Exception>(ex =>
            {
                logger?.LogWarning(ex,
                    "Package update: reading install record {Path} failed; skipping {Id}.",
                    recordPath, pkg.Id);
                return Observable.Return<PackageManifest?>(null);
            })
            .SelectMany(record => record is null
                // Not installed here → nothing to remind anyone about.
                ? Observable.Return(Unit.Default)
                : DeclaredDisabledRetirement.IsRetiring(record, retiring)
                    ? Skip(pkg, retiring, logger)
                : Decide(hub, meshService, accessService, source, sourceRef, pkg, record, recordPath,
                    provenance, logger, binding, listed, mounted));
    }

    private static IObservable<Unit> Skip(PackageManifest pkg, DeclaredDisabledRetirement.RetireState retiring, ILogger? logger)
    {
        if (retiring.Unreadable is null)
            logger?.LogInformation(
                "Package update: {Id} is being retired by a feature flag declared off, so it is not updated unattended.", pkg.Id);
        else
            logger?.LogWarning(
                "Package update: {Id} is not updated unattended this pass: {Why}.", pkg.Id, retiring.Why);
        return Observable.Return(Unit.Default);
    }

    private static IObservable<Unit> Decide(
        IMessageHub hub,
        IMeshService meshService,
        AccessService accessService,
        IPackageSource source,
        string sourceRef,
        PackageManifest pkg,
        PackageManifest record,
        string recordPath,
        string provenance,
        ILogger? logger,
        InstallOriginBinding? binding,
        IReadOnlySet<string>? listed,
        IReadOnlySet<string>? mounted)
    {
        // 🚨 A LISTING without a hash is not evidence of a change — it is the ABSENCE of evidence,
        // and the two must not be confused. Without a `manifest.lock` the source states no content
        // identity, so "has it changed" is unanswerable; answering "yes" would act on the EVENT
        // instead of the content, which is the one property this whole path is built on: the webhook
        // would re-install the module on every green build of the repo (a doc-only commit elsewhere
        // included), and the boot reconcile on every single pod start.
        //
        // So: refuse, and say so. A module with no content identity can never auto-update, and that
        // is an authoring defect in the module's CI (Doc/Architecture/PluginAuthoring) rather than
        // something to paper over here — logged at Warning precisely so it does not become a quiet
        // "my plugin never updates".
        //
        // 🚨 This is checked BEFORE the equality gate below, not after. `null == null` is *equal*,
        // so an equality-first order would silently absorb the commonest shape of this defect — both
        // sides missing a manifest.lock — into "nothing changed" and never say a word (Copilot catch).
        if (string.IsNullOrEmpty(pkg.ModuleVersion))
        {
            logger?.LogWarning(
                "Package update: {Id} has no module content identity (the source's listing carries no "
                + "moduleVersion{RecordSide}), so it cannot be reconciled and will NOT auto-update. Its CI "
                + "must emit a manifest.lock sidecar; until then the catalog card's manual Update is the "
                + "only path. {Provenance}",
                pkg.Id,
                string.IsNullOrEmpty(record.ModuleVersion) ? ", and neither does the install record" : "",
                provenance);
            return Observable.Return(Unit.Default);
        }

        // 🚨 The OTHER side missing is a different case and is NOT refused (2026-10-15). A record
        // installed before its repository's CI emitted a manifest.lock carries no moduleVersion,
        // while the listing now states one. The record therefore cannot claim to EQUAL the listed
        // content — what it holds is unknown — so the listed identity is a change: an Auto record
        // installs unattended (which stamps the moduleVersion, so the next pass compares normally
        // and stays silent), a Notify record is reminded once (NotifiedModuleVersion), a pinned one
        // is left alone. Refusing here left every package installed before its repo emitted locks
        // stuck forever behind a manual click — measured on an enterprise client's test instance,
        // where three packages logged "the install record's moduleVersion is empty" on every
        // green build after their repository started committing locks.
        if (string.IsNullOrEmpty(record.ModuleVersion))
        {
            // A pinned legacy record is left alone on EVERY path, bound or not, before the floor
            // gate: the identity gate used to stop it here, and taking the candidate as a change
            // must not let an unbound (registry) pass stamp a hold or dispatch a ticket for a
            // package the administrator pinned (review on #6797).
            if (record.EffectiveUpdatePolicy == PackageUpdatePolicy.None)
            {
                logger?.LogInformation(
                    "Package update: {Id} is pinned and its install record carries no moduleVersion; the "
                    + "candidate {Candidate} is not decided. {Provenance}", pkg.Id, pkg.ModuleVersion, provenance);
                return Observable.Return(Unit.Default);
            }
            logger?.LogInformation(
                "Package update: {Id}'s install record carries no moduleVersion (installed before its "
                + "source emitted a manifest.lock); the listed {Candidate} is taken as a change. {Provenance}",
                pkg.Id, pkg.ModuleVersion, provenance);
        }

        // 🚨 THE gate: content identity, not the event that woke us. Equal module hashes ⇒ nothing in
        // this module changed ⇒ stay completely silent — no notification, and not one file fetched.
        // 🚨 …but an equal hash is the SAME content, so its declarations are the candidate's too. A
        // record adopted before the adoption carried the requirements (AdoptedFromSync) still states
        // the requirements of the release it was first installed at — measured on the plugin registry:
        // Governance recorded 4.0.3 with floor 4.0.13516 and the September release's `AI@^1.0.0`, and
        // that one stale line refused every line-4 module-set proposal against the landed AI 4.0.3.
        // Nothing else rewrites it (the content never changes again), so this gate heals it in place:
        // no file is fetched and nothing is told — only the record's requirements are corrected. Ahead
        // of the ORIGIN gate below by design: the requirements live in the hashed index.json, so a
        // candidate at this hash — from whichever origin — declares exactly what the installed bytes
        // declare; it can make the record agree with its own content and with nothing else.
        // 🚨 …provided the hash was taken over THAT index.json (HashCoversDeclarations). A repository
        // raises a requirement before its manifest.lock is settled, and that listing carries the old
        // hash with the new requirements: healing from it and from a settled listing in turn rewrote
        // the record on every pass. The raised requirement arrives with the hash that covers it.
        // 🚨 …and a hold on a record AT the candidate's content names another candidate (#9295):
        // every stamp site is reached only when record ≠ candidate, so once the served candidate
        // equals the installed content the hold is stale — and this gate returns before any path
        // that clears one. Measured on memex 2026-12-19: MyAi, Publish, Video held 17–22 days.
        // 🚨 …unless ANOTHER pass lists a version at least as new and stated the hold: then it is that
        // pass's to end. Clearing it here and stamping it there rewrote the record on every pass
        // (PackageHoldAuthority).
        var pass = PackageHoldAuthority.PassOf(binding, source);
        if (string.Equals(record.ModuleVersion, pkg.ModuleVersion, StringComparison.Ordinal))
            // Only a pass that speaks for the record's origin clears it (the unbound registry lane, or
            // a pass bound to the origin the record was installed from): a foreign watched repository
            // listing the same content did not decide the hold, and clearing it there would let the
            // lane that did re-stamp it with a new since-when on its next pass.
            return ClearHoldAtCandidate(binding, pass, hub, accessService, pkg, record, recordPath, logger)
                .SelectMany(_ => !pkg.HashCoversDeclarations || DeclaresAsTheCandidate(record, pkg)
                    ? Observable.Return(Unit.Default)
                    : HealDeclarations(hub, accessService, pkg, record, recordPath, logger))
                .SelectMany(_ => RemoveLeftoverTypesOnce(hub, pkg, record, binding, logger));

        // 🚨 THE ORIGIN gate (MeshWeaver#6526), before anything is written or told: a candidate from
        // a repository the package was not installed from is not an update of THIS install. After
        // the equality gate, so an unchanged module never costs a census of the watched origins;
        // before the floor gate, so a foreign candidate cannot even stamp a hold on the record.
        // 🚨 The registry pass has no origin of its own to compare, so it asks the other way round
        // (MeshWeaver#9447): a package installed from a repository this instance STILL mounts belongs to
        // that mount. Taking the registry's build would prune the nodes only the mount ships and record
        // the registry as the origin, after which the mount's own pass is the foreign one for good. A
        // repository that is no longer mounted is a former source, and the registry takes over from it.
        if (binding is null && record.Origin is { } origin && mounted?.Contains(origin) == true)
        {
            logger?.LogInformation(
                "Package update: {Id} was installed from {Recorded}, which this instance still mounts; the "
                + "registry's candidate {Candidate} is ignored (MeshWeaver#9447). Removing the mount hands the "
                + "package to the registry. {Provenance}",
                pkg.Id, origin, pkg.ModuleVersion, provenance);
            return Observable.Return(Unit.Default);
        }
        if (binding is null)
            return DecideBound(hub, meshService, accessService, source, sourceRef, pkg, record, recordPath,
                provenance, logger, listed, pass);
        // A pinned package is skipped on a bound pass, BEFORE the floor gate: nothing moves for it, so
        // nothing is bound, refused, held or dispatched. Handing it to DecideBound would let a candidate
        // from ANY watched repository — a foreign one included — stamp or clear HeldUpdate and dispatch
        // a blocking ticket for a package the administrator pinned (review on MeshWeaver#6541).
        if (record.EffectiveUpdatePolicy == PackageUpdatePolicy.None)
        {
            logger?.LogInformation(
                "Package update: {Id} is pinned; the candidate {Candidate} listed by {Origin} is not decided "
                + "(nothing moves for a pinned package). {Provenance}",
                pkg.Id, pkg.ModuleVersion, binding.Origin, provenance);
            return Observable.Return(Unit.Default);
        }
        return BindOrigin(hub, meshService, accessService, pkg, record, recordPath, binding, logger)
            .SelectMany(bound => bound is null
                ? Observable.Return(Unit.Default)
                : DecideBound(hub, meshService, accessService, source, sourceRef, pkg, bound, recordPath,
                    provenance, logger, listed, pass));
    }

    /// <summary>
    /// 🚨 Binds one candidate to the install record's origin (MeshWeaver#6526,
    /// <see cref="InstallOrigin.Decide"/>). Emits the record to decide on — with its origin ADOPTED
    /// when this is the only watched origin listing the package — or null when the candidate must
    /// not be taken: a foreign origin (ignored), two or more listing origins (refused, by name, on
    /// the platform bell), or an incomplete census (neither, this pass).
    /// </summary>
    private static IObservable<PackageManifest?> BindOrigin(
        IMessageHub hub,
        IMeshService meshService,
        AccessService accessService,
        PackageManifest pkg,
        PackageManifest record,
        string recordPath,
        InstallOriginBinding binding,
        ILogger? logger)
    {
        var census = string.IsNullOrEmpty(record.Origin)
            ? binding.Census(pkg.Id)
                .Take(1)
                .Select(c => (OriginCensus?)c)
                .Catch((Exception ex) =>
                {
                    logger?.LogWarning(ex,
                        "Package update: which watched repositories list {Id} could not be read.", pkg.Id);
                    return Observable.Return<OriginCensus?>(null);
                })
                .DefaultIfEmpty(null)
            : Observable.Return<OriginCensus?>(null);

        return census.SelectMany(c =>
        {
            switch (InstallOrigin.Decide(record.Origin, binding.Origin, c))
            {
                case OriginVerdict.Bound:
                    return Observable.Return<PackageManifest?>(record);

                case OriginVerdict.Foreign:
                    logger?.LogInformation(
                        "Package update: {Id} was installed from {Recorded}; the candidate {Candidate} listed by "
                        + "{Origin} is ignored (MeshWeaver#6526).",
                        pkg.Id, record.Origin, pkg.ModuleVersion, binding.Origin);
                    return Observable.Return<PackageManifest?>(null);

                case OriginVerdict.Adopt:
                    logger?.LogInformation(
                        "Package update: {Id} records no origin; {Origin} is the only watched repository "
                        + "listing it, so the record adopts it (MeshWeaver#6526).", pkg.Id, binding.Origin);
                    return AdoptOrigin(hub, accessService, recordPath, record, binding.Origin, logger);

                case OriginVerdict.Ambiguous:
                    var candidates = c!.Listing.Add(binding.Origin);
                    var listed = string.Join(", ", candidates);
                    var name = pkg.Name ?? pkg.Id;
                    logger?.LogWarning(
                        "Package update: {Id} records no origin and {Count} watched repositories list it "
                        + "({Origins}); the update is REFUSED until an administrator installs it from one "
                        + "of them (MeshWeaver#6526).", pkg.Id, candidates.Count, listed);
                    return Notify(
                            hub, meshService, accessService, recordPath, pkg, record, OriginAmbiguousKind,
                            LocalizableText.Keyed(
                                $"Update refused: {name}",
                                "notification.packageUpdate.originAmbiguous.title", ("name", name)),
                            LocalizableText.Keyed(
                                $"A new build of {name} is available, but this install does not record "
                                + $"which repository it came from, and {candidates.Count} watched "
                                + $"repositories list it: {listed}. It was NOT applied. Install it again "
                                + "from the repository it belongs to; later updates then come from there only.",
                                "notification.packageUpdate.originAmbiguous.body",
                                ("name", name), ("count", candidates.Count), ("origins", listed)),
                            logger)
                        .Select(_ => (PackageManifest?)null);

                default:
                    logger?.LogWarning(
                        "Package update: {Id} records no origin, and not every watched repository could be "
                        + "read ({Unread}); it is neither adopted nor updated from {Origin} this pass "
                        + "(MeshWeaver#6526).",
                        pkg.Id, c is null ? "the census failed" : string.Join(", ", c.Unread), binding.Origin);
                    return Observable.Return<PackageManifest?>(null);
            }
        });
    }

    /// <summary>Records <paramref name="origin"/> on an install record that named none, and hands
    /// the decision the record AS WRITTEN. Only an EMPTY origin is filled: a concurrent install that
    /// stamped one first wins — and then the record names a different origin, so this candidate is
    /// not bound to it and the pass takes nothing (the next pass decides against the live record).</summary>
    private static IObservable<PackageManifest?> AdoptOrigin(
        IMessageHub hub, AccessService accessService, string recordPath, PackageManifest record,
        string origin, ILogger? logger)
    {
        // RunAsSystem, never Observable.Using (#1790): the install-records partition is System-owned.
        return accessService.RunAsSystem(() => hub.GetMeshNodeStream(recordPath)
                .Update<PackageManifest>(current => string.IsNullOrEmpty(current.Origin)
                    ? current with { Origin = origin }
                    : current))
            .Take(1)
            // 🚨 The record the update EMITTED, never the pre-write snapshot: a concurrent install or
            // policy edit may have won, and deciding on the snapshot would act on stale policy and
            // authorization fields — or bind a candidate to an origin the record no longer names
            // (review on MeshWeaver#6541).
            .Select(node => node.ContentAs<PackageManifest>(hub.JsonSerializerOptions))
            .Select(current =>
            {
                if (current is not null && string.Equals(current.Origin, origin, StringComparison.Ordinal))
                    return current;
                logger?.LogInformation(
                    "Package update: {Path} was not adopted for {Origin} — the record now names {Recorded}; "
                    + "nothing is taken this pass (MeshWeaver#6526).",
                    recordPath, origin, current?.Origin ?? "(unreadable)");
                return null;
            })
            // An update that answered nothing proves no adoption: take nothing this pass.
            .DefaultIfEmpty(null)
            .Catch((Exception ex) =>
            {
                // Not adopted ⇒ not bound ⇒ not updated this pass; the next pass adopts again.
                logger?.LogWarning(ex, "Package update: recording the origin of {Path} failed.", recordPath);
                return Observable.Return<PackageManifest?>(null);
            });
    }

    /// <summary>The floor and policy half of <see cref="Decide"/> — reached once the candidate is
    /// bound to the record's origin, or the pass is unbound.</summary>
    private static IObservable<Unit> DecideBound(
        IMessageHub hub,
        IMeshService meshService,
        AccessService accessService,
        IPackageSource source,
        string sourceRef,
        PackageManifest pkg,
        PackageManifest record,
        string recordPath,
        string provenance,
        ILogger? logger,
        IReadOnlySet<string>? listed,
        string pass)
        // 🚨 WHICH REPOSITORY A PACKAGE SYNCS FROM never depends on whether its next version's floor
        // is met (maintainer, 2026-12-03). The re-point runs BEFORE the floor gate: measured on the
        // company instance, Crm 4.4.1 (floor 4.0.14836) was floor-held on 4.0.14827, the floor gate
        // returned before the policy step, and Crm/_GitSync stayed on the archived repository for a
        // whole roll cycle. Moving the sync source writes no content: the sync applies its own floor
        // gate before it lands anything, so a floor-held package stays held.
        => FollowPublication(hub, pkg, record, listed, logger)
            .SelectMany(_ => DecideFloor(hub, meshService, accessService, source, sourceRef, pkg, record,
                recordPath, provenance, logger, pass));

    /// <summary>
    /// <see cref="SyncSourceFollowsPublication.Reconcile"/> for a package set to update automatically
    /// (the only policy under which this lane moves anything). Emits once; never faults.
    /// </summary>
    private static IObservable<Unit> FollowPublication(
        IMessageHub hub, PackageManifest pkg, PackageManifest record, IReadOnlySet<string>? listed, ILogger? logger)
        => record.EffectiveUpdatePolicy == PackageUpdatePolicy.Auto && listed is not null
            ? SyncSourceFollowsPublication.Reconcile(hub, pkg, record, listed, logger)
                .Select(_ => Unit.Default)
                .DefaultIfEmpty(Unit.Default)
                .Catch((Exception ex) =>
                {
                    logger?.LogWarning(ex, "Package update: whether {Id}'s sync source follows its publication could not be decided.", pkg.Id);
                    return Observable.Return(Unit.Default);
                })
            : Observable.Return(Unit.Default);

    /// <summary>The floor half of <see cref="DecideBound"/>.</summary>
    private static IObservable<Unit> DecideFloor(
        IMessageHub hub,
        IMeshService meshService,
        AccessService accessService,
        IPackageSource source,
        string sourceRef,
        PackageManifest pkg,
        PackageManifest record,
        string recordPath,
        string provenance,
        ILogger? logger,
        string pass)
    {
        // 🚨 policy package-min-mesh-version — the candidate is USABLE here only if the running
        // platform satisfies its declared floor. A held candidate is neither applied nor offered:
        // the installed version keeps running (R1), the record says why, and the next reconcile
        // after the platform rolls applies it. Before the policy switch, so no lane reminds an
        // administrator of an update this platform cannot run (2026-09-27: Store 1.16 and Hosting
        // synced onto 3.0.0-ci.9412/9414 and left 14 NodeTypes with no usable assembly).
        var floor = PackagePlatformFloorGate.Evaluate(hub, pkg);
        if (floor.IsHeld)
            // Not MayHold: a floor states a fact about THIS candidate whatever its number, so only a newer
            // version another pass holds keeps it off the record.
            return PackageHoldAuthority.AnotherPassHolds(record, pkg, pass)
                ? LeaveTheHold(hub, accessService, recordPath, pkg, record, logger)
                : PackagePlatformFloorGate.RecordHold(hub, pkg, record, floor, logger, pass);
        if (floor.Kind == PlatformFloorKind.Advisory)
            logger?.LogInformation("Package update: {Id} {Advisory}", pkg.Id, floor.Reason);

        // 🚨 The floor is MET now. A record still saying "held: … updates when the platform rolls"
        // is a lie from here on — measured on the control instance 2026-10-04: Plugins/Hosting and
        // 22 others kept "running 3.0.0-ci.9885" after the roll to 9887, and the fleet's only
        // record of a hold read as current. The decision below may still hold the package for
        // ANOTHER reason (sync-owned content), and then it says so in its own words.
        // Only a FLOOR hold ends because the floor is met; a hold for another reason is re-decided by
        // the lane that stamped it and keeps its since-when (review on MeshWeaver#6065).
        // …and only by the pass whose listing it is: this candidate's met floor says nothing about the
        // newer version another pass holds.
        // 🚨 …and in ONE write with whatever replaces it (MeshWeaver#10317). While the instance rolls, a
        // process on the older platform reads the same record: between a clear and the sync hold that
        // followed it, that process found no note, stated the floor hold again and sent a second ticket.
        // So the policy half ends the note where it takes a decision that leaves none.
        var floorHoldEnded = PackagePlatformFloorGate.IsFloorHold(record.HeldUpdate)
                             && !PackageHoldAuthority.AnotherPassHolds(record, pkg, pass);
        return DecidePolicy(
            hub, meshService, accessService, source, sourceRef, pkg, record, recordPath, provenance, logger, pass,
            floorHoldEnded);
    }

    /// <summary>The policy half of <see cref="Decide"/> — reached only once the floor is met.</summary>
    private static IObservable<Unit> DecidePolicy(
        IMessageHub hub,
        IMeshService meshService,
        AccessService accessService,
        IPackageSource source,
        string sourceRef,
        PackageManifest pkg,
        PackageManifest record,
        string recordPath,
        string provenance,
        ILogger? logger,
        string pass,
        bool floorHoldEnded)
    {
        var delta = DescribeDelta(pkg, record);
        var detail = Describe(delta);
        var name = pkg.Name ?? pkg.Id;

        var policy = record.EffectiveUpdatePolicy;
        logger?.LogInformation(
            "Package update: {Id} has an update ({Old} → {New}; {Detail}); updatePolicy={Policy}. {Provenance}",
            pkg.Id, record.ModuleVersion, pkg.ModuleVersion, detail, policy, provenance);

        // 🚨 MeshWeaver#6192 — a candidate whose declared requirement the LOADED dependency does not
        // meet is neither applied nor offered on the lanes where THIS lane would write or remind: the
        // installed version keeps running and the record says which dependency has to be loaded. A
        // sync-owned partition is not gated here — its sync source applies the same rule before it
        // writes (ModuleSyncDecision.DeclineUnmetRequirements), and a record must adopt what that
        // owner has already landed.
        IObservable<Unit> UnlessADependencyHolds(Func<PackageManifest, IObservable<Unit>> proceed) =>
            PackageDependencyFloorGate.Evaluate(hub, pkg, logger).SelectMany(unmet => unmet is null
                ? (PackageHoldAuthority.AnotherPassHolds(record, pkg, pass)
                    ? Observable.Return(record)
                    : PackageDependencyFloorGate.ClearMetHold(hub, record, logger)).SelectMany(proceed)
                : PackageHoldAuthority.AnotherPassHolds(record, pkg, pass)
                    ? LeaveTheHold(hub, accessService, recordPath, pkg, record, logger)
                    : PackageDependencyFloorGate.RecordHold(hub, pkg, record, unmet, logger, pass));

        // The met floor hold ends here for every decision that leaves no note of its own. A dependency or sync
        // hold replaces it, and an install's record stamp drops it, each in its own single write.
        IObservable<Unit> WithoutTheMetFloorHold(Func<PackageManifest, IObservable<Unit>> proceed) =>
            (floorHoldEnded
                ? ClearFloorHold(hub, accessService, recordPath, pkg, record, logger)
                : Observable.Return(record)).SelectMany(proceed);

        // 🚨 MeshWeaver#10317 — a different content hash does not say which way it differs. A starting process
        // installs the configured ref's tip, and moments later its build watcher replays the last RECORDED
        // green build, an earlier commit: this lane then "updated" the package back to the release before,
        // and the safety net re-reads that same build, so nothing here moved it forward until the next one.
        IObservable<Unit> UnlessItGoesBack(Func<PackageManifest, IObservable<Unit>> proceed) =>
            GoesBack(hub, record, pkg, pass)
                ? WithoutTheMetFloorHold(noted =>
                    SkipOlder(hub, accessService, recordPath, pkg, noted, sourceRef, pass, logger))
                : UnlessADependencyHolds(proceed);

        // The PACKAGE's own policy decides — never the platform's image policy (Admin/UpdatePolicy),
        // which governs the image roll alone since 2026-09-14.
        return policy switch
        {
            // 🚨 …and the policy decides only whether this lane WANTS to write. Whether it MAY is a
            // second question, and #4355 is what it cost to leave unasked: a partition whose content
            // a sync source keeps at the sealed commit has an owner already, and this lane writing
            // into it is a second writer with its own books. The apply is therefore gated on
            // ownership and DEGRADES TO THE REMINDER — never a silent skip, and never a write that
            // lands sources this instance has no proven bundle for. Only the unattended apply is
            // gated: a human clicking Update is the documented escape (Doc/Architecture/SyncRefContract
            // draws the same line), and it goes through the full install, never a delta.
            //
            // The CANDIDATE's target partition, because that is where this apply's writes would
            // land — not the record's, which is the partition an existing baseline describes and is
            // the question CatalogLayoutAreas asks. They are the same for every package that does
            // not move partitions, and where they differ each side asks about the one it means.
            PackageUpdatePolicy.Auto => PartitionContentOwnership
                .Observe(hub, PackageInstaller.TargetPartitionOf(pkg.Id, pkg), pkg.Id, logger)
                .SelectMany(ownership => ownership.InstallerOwnsTheContent
                    ? UnlessItGoesBack(current => ApplyUnlessOvertaken(
                        hub, accessService, sourceRef, pkg, recordPath, pass, logger,
                        () => Apply(
                            hub, meshService, accessService, source, sourceRef, pkg, current,
                            recordPath, provenance, delta, logger))
                        // The install's stamp ended the note. One that is still there belongs to an install
                        // that did not happen, and its floor is met.
                        .SelectMany(_ => WithoutTheMetFloorHold(_ => Observable.Return(Unit.Default))))
                    // 🚨 Sync-owned — but has the sync ALREADY landed this very content? Then there
                    // is nothing to write and no second writer: the record adopts the candidate and
                    // the module lane (RegistryUpdateReconciler.AdoptOne) lands its code in the same
                    // pass. This is the convergence the 10-03/10-04 holds lacked (maintainer,
                    // 2026-10-04: "a module held because _GitSync owns the partition must also
                    // converge, without a manual step").
                    // (A sync source that no longer follows the package's publication was already
                    // re-pointed in DecideBound, ahead of the floor gate — SyncSourceFollowsPublication.)
                    : ownership.Owner == PartitionContentOwner.SyncSource
                        ? PartitionContentOwnership
                            .SyncedModules(hub, PackageInstaller.TargetPartitionOf(pkg.Id, pkg))
                            .SelectMany(synced => PartitionContentOwnership.SyncDelivered(ownership, synced, pkg.Id, pkg.ModuleVersion)
                                ? AdoptSyncedContent(hub, accessService, recordPath, pkg, logger)
                                : PackageHoldAuthority.MayHold(record, pkg, pass)
                                    ? HoldForSync(hub, meshService, accessService, recordPath, pkg, record,
                                        ownership, synced, name, detail, delta, provenance, logger, pass)
                                    : WithoutTheMetFloorHold(noted => LeaveTheHold(hub, accessService, recordPath, pkg, noted, logger)))
                        : WithoutTheMetFloorHold(noted => Notify(
                        hub, meshService, accessService, recordPath, pkg, noted, SyncOwnedPartitionKind,
                        LocalizableText.Keyed(
                            $"Update held: {name}",
                            "notification.packageUpdate.held.title", ("name", name)),
                        LocalizableText.Keyed(
                            $"A new build of {name} is available ({detail}), and this package "
                            + "is set to update automatically — but it was NOT applied. "
                            + ownership.Because + ". Applying it here would leave two writers with "
                            + "separate records of one partition (MeshWeaver#4355). " + provenance + ".",
                            BodyKey("held", delta),
                            ("name", name), ("changed", delta?.Changed), ("removed", delta?.Removed),
                            ("because", ownership.Because), ("provenance", provenance)),
                        logger))),
            PackageUpdatePolicy.Notify => UnlessItGoesBack(_ => WithoutTheMetFloorHold(current => Notify(
                hub, meshService, accessService, recordPath, pkg, current, UpdateAvailableKind,
                LocalizableText.Keyed(
                    $"Update available: {name}",
                    "notification.packageUpdate.available.title", ("name", name)),
                LocalizableText.Keyed(
                    $"A new build of {name} is available ({detail}). {provenance}.",
                    BodyKey("available", delta),
                    ("name", name), ("changed", delta?.Changed), ("removed", delta?.Removed),
                    ("provenance", provenance)),
                logger))),
            // Pinned: the update exists, the log says so, and nothing else moves — no notification
            // either, because the administrator chose not to be reminded.
            _ => WithoutTheMetFloorHold(_ => Observable.Return(Unit.Default)),
        };
    }

    /// <summary>
    /// The floor that held an update is met: clear the hold on the record (sentence, dispatch,
    /// stamps) and hand the decision the CURRENT record. Never faults — a stamp that could not be
    /// written costs one stale line, never the update itself.
    /// </summary>
    private static IObservable<PackageManifest> ClearFloorHold(
        IMessageHub hub, AccessService accessService, string recordPath, PackageManifest pkg, PackageManifest record,
        ILogger? logger)
    {
        logger?.LogInformation(
            "Package update: {Id} — the platform now satisfies the floor that held it ({Held}); the hold "
            + "is cleared and the update is decided again.", record.Id, record.HeldUpdate);
        var cleared = PackageHoldAuthority.WithoutHold(record);
        // RunAsSystem, never Observable.Using (#1790): the install-records partition is System-owned.
        return accessService.RunAsSystem(() => hub.GetMeshNodeStream(recordPath)
                // Only the note that was judged met: one stated since this pass read the record stays.
                .Update<PackageManifest>(current => string.Equals(current.HeldUpdate, record.HeldUpdate, StringComparison.Ordinal)
                    ? PackagePlatformFloorGate.WithFloorMet(PackageHoldAuthority.WithoutHold(current), pkg, DateTimeOffset.UtcNow)
                    : current))
            .Take(1)
            .Select(_ => cleared)
            .DefaultIfEmpty(cleared)
            .Catch((Exception ex) =>
            {
                logger?.LogWarning(ex, "Package update: clearing the met floor hold on {Path} failed.", recordPath);
                return Observable.Return(cleared);
            });
    }

    /// <summary>
    /// 🚨 <b>The convergence of a SYNC-OWNED package</b> (maintainer, 2026-10-04). The partition's
    /// sync source has landed exactly the candidate's content, so nothing is written to the
    /// partition — the record ADOPTS the candidate (version, content hash, file map, floor) and
    /// any hold clears. One writer stays one writer: the installer only brings its own books in
    /// line with what the owner landed, which is the repair One Partition, One Bookkeeping asks of
    /// every lane ("whichever writer lands content must leave the other writer's record
    /// consistent"). The module lane that follows in the same pass then lands the module whose
    /// content this is (<c>RegistryUpdateReconciler.AdoptOne</c>).
    /// </summary>
    internal static IObservable<Unit> AdoptSyncedContent(
        IMessageHub hub, AccessService accessService, string recordPath, PackageManifest pkg, ILogger? logger)
    {
        logger?.LogInformation(
            "Package update: {Id} — its partition's sync source has already landed {Version} ({Hash}); "
            + "the install record adopts it (no content written) and its module lands in this pass.",
            pkg.Id, pkg.ReleasedVersion ?? pkg.Version, pkg.ModuleVersion);
        return accessService.RunAsSystem(() => hub.GetMeshNodeStream(recordPath)
                .Update<PackageManifest>(current => AdoptedFromSync(current, pkg, DateTimeOffset.UtcNow)))
            .Take(1)
            .Select(_ => Unit.Default)
            .DefaultIfEmpty(Unit.Default)
            .Catch((Exception ex) =>
            {
                logger?.LogWarning(ex, "Package update: adopting the synced content of {Id} on {Path} failed.",
                    pkg.Id, recordPath);
                return Observable.Return(Unit.Default);
            });
    }

    /// <summary>The record after adopting a candidate the sync has landed (pure). Policy, the
    /// authorizing principal and every other install-time field are kept, except the package's own
    /// <see cref="PackageManifest.PreInstalled"/> declaration, which is taken from the candidate.
    ///
    /// <para>🚨 <b>The declaration is the candidate's, never the record's</b> (MeshWeaver.Plugins#4962).
    /// <c>preInstalled</c> is a fact the PACKAGE states on its root at the version being adopted. Kept
    /// from the record, a package that stopped being pre-installed would stay recorded as part of the
    /// platform baseline through every later adoption. The incident is told in
    /// <c>Doc/Architecture/OnePartitionOneBookkeeping</c>.</para></summary>
    /// <param name="current">The record as it stands.</param>
    /// <param name="pkg">The candidate.</param>
    /// <param name="now">Now.</param>
    internal static PackageManifest AdoptedFromSync(PackageManifest current, PackageManifest pkg, DateTimeOffset now) =>
        current with
        {
            Version = pkg.Version ?? current.Version,
            ReleasedVersion = pkg.ReleasedVersion ?? current.ReleasedVersion,
            ModuleVersion = pkg.ModuleVersion,
            MinMeshVersion = pkg.MinMeshVersion,
            PreInstalled = pkg.PreInstalled,
            Requires = pkg.Requires ?? [],
            InstalledFiles = pkg.ManifestFiles ?? current.InstalledFiles,
            InstalledAtUtc = now,
            NotifiedModuleVersion = pkg.ModuleVersion,
            HeldUpdate = null,
            HeldUpdateDispatch = null,
            HeldUpdateDispatchedAt = null,
            HeldSince = null,
            HeldFrom = null,
            OlderListingSkipped = null,
            FloorMet = null,
            FloorMetAt = null,
        };

    /// <summary>Whether <paramref name="record"/> already states the requirements the candidate at
    /// the SAME content declares (pure). Only the requirements: they live in the package's
    /// <c>index.json</c>, so two listings whose hash COVERS that file
    /// (<see cref="PackageManifest.HashCoversDeclarations"/>) cannot disagree about them; any other
    /// listing corrects nothing. The platform floor is deliberately not compared —
    /// a floor-only re-stamp is settled without moving the hash (<c>gen-manifests.py</c>), so two
    /// listings of one hash CAN carry different floors and a heal of it would flip between them.</summary>
    /// <param name="record">The install record.</param>
    /// <param name="pkg">The candidate, at the record's content hash.</param>
    internal static bool DeclaresAsTheCandidate(PackageManifest record, PackageManifest pkg) =>
        (record.Requires ?? []).SequenceEqual(pkg.Requires ?? [], StringComparer.Ordinal);

    /// <summary>The record with the requirements of the candidate at its own content hash (pure);
    /// nothing install-time moves.</summary>
    /// <param name="current">The record as it stands.</param>
    /// <param name="pkg">The candidate, at the record's content hash.</param>
    internal static PackageManifest WithCandidateDeclarations(PackageManifest current, PackageManifest pkg) =>
        current with { Requires = pkg.Requires ?? [] };

    private static IObservable<Unit> HealDeclarations(
        IMessageHub hub, AccessService accessService, PackageManifest pkg, PackageManifest record,
        string recordPath, ILogger? logger)
        => accessService.RunAsSystem(() => hub.GetMeshNodeStream(recordPath)
                .Update<PackageManifest>(current =>
                {
                    // Re-checked on the owner's current value: a concurrent install that moved the
                    // record to other content keeps its own declarations — and says so.
                    if (!string.Equals(current.ModuleVersion, pkg.ModuleVersion, StringComparison.Ordinal))
                    {
                        logger?.LogInformation(
                            "Package update: {Id}'s install record moved to other content ({Now}) before its "
                            + "requirements could be corrected; left as it is.", pkg.Id, current.ModuleVersion);
                        return current;
                    }
                    if (DeclaresAsTheCandidate(current, pkg))
                        return current;
                    logger?.LogInformation(
                        "Package update: {Id}'s install record is at the listed content ({Hash}) but states "
                        + "other requirements ([{Old}]); taking the content's own ([{New}]). No content is written.",
                        pkg.Id, pkg.ModuleVersion, string.Join(", ", current.Requires ?? []),
                        string.Join(", ", pkg.Requires ?? []));
                    return WithCandidateDeclarations(current, pkg);
                }))
            .Take(1)
            .Select(_ => Unit.Default)
            .DefaultIfEmpty(Unit.Default)
            .Catch((Exception ex) =>
            {
                logger?.LogWarning(ex, "Package update: correcting the requirements of {Id} on {Path} failed.",
                    pkg.Id, recordPath);
                return Observable.Return(Unit.Default);
            });

    /// <summary>Whether <paramref name="record"/> carries a hold although it is AT the candidate's
    /// content — a hold decided for another candidate, stale now (pure, #9295).</summary>
    internal static bool HoldsForAnotherCandidate(PackageManifest record, PackageManifest pkg) =>
        !string.IsNullOrEmpty(record.HeldUpdate)
        && !string.IsNullOrEmpty(pkg.ModuleVersion)
        && string.Equals(record.ModuleVersion, pkg.ModuleVersion, StringComparison.Ordinal);

    /// <summary>Whether a pass may clear a hold on the record it reconciles (pure, #9295): an unbound
    /// pass (the registry lane, <paramref name="passOrigin"/> null) always may; a bound pass only when
    /// the record names an origin and the pass is bound to it (<see cref="InstallOrigin.Decide"/> is
    /// <see cref="OriginVerdict.Bound"/>), the origin gate every other clear sits behind.</summary>
    /// <param name="recordOrigin">The install record's origin, or null.</param>
    /// <param name="passOrigin">The origin the pass is bound to, or null for an unbound pass.</param>
    internal static bool SpeaksForTheRecord(string? recordOrigin, string? passOrigin) =>
        passOrigin is null
        || (!string.IsNullOrEmpty(recordOrigin)
            && InstallOrigin.Decide(recordOrigin, passOrigin, null) == OriginVerdict.Bound);

    /// <summary>
    /// 🚨 An update also removes the types an EARLIER version left behind. A package that has no newer version
    /// gets no update, so those types stayed, and every start on a new platform build reported them as types
    /// without a bundle (MeshWeaver#10356). So the first pass of a process that finds the package at the
    /// version its source serves asks the same question once.
    ///
    /// <para>Under the conditions of an unattended update: the package updates by itself, the source is the one
    /// it was installed from, and the installer owns the partition's content. While a sync source writes there,
    /// the install record does not say what belongs in it.</para>
    /// </summary>
    private static IObservable<Unit> RemoveLeftoverTypesOnce(
        IMessageHub hub, PackageManifest pkg, PackageManifest record, InstallOriginBinding? binding, ILogger? logger)
    {
        if (record.EffectiveUpdatePolicy != PackageUpdatePolicy.Auto
            || !SpeaksForTheRecord(record.Origin, binding?.Origin)
            || hub.ServiceProvider.GetService<LeftoverTypeSearches>() is not { } searches
            || searches.IsDone(pkg.Id, pkg.ModuleVersion))
            return Observable.Return(Unit.Default);
        return PartitionContentOwnership.Observe(hub, PackageInstaller.TargetPartitionOf(record.Id, record))
            .SelectMany(ownership => ownership.InstallerOwnsTheContent
                ? PackageInstaller.RemoveLeftoverTypes(hub, record, logger)
                // A sync source is an answer, and an ownership nobody could read is not one.
                : Observable.Return(ownership.Owner == PartitionContentOwner.SyncSource))
            .Do(answered =>
            {
                if (answered)
                    searches.Done(pkg.Id, pkg.ModuleVersion);
            })
            .Select(_ => Unit.Default);
    }

    private static IObservable<Unit> ClearHoldAtCandidate(
        InstallOriginBinding? binding, string pass,
        IMessageHub hub, AccessService accessService, PackageManifest pkg, PackageManifest record,
        string recordPath, ILogger? logger)
    {
        bool Ends(PackageManifest r) => HoldsForAnotherCandidate(r, pkg)
            && SpeaksForTheRecord(r.Origin, binding?.Origin)
            && !PackageHoldAuthority.AnotherPassHolds(r, pkg, pass);
        if (!Ends(record))
            return Observable.Return(Unit.Default);
        logger?.LogInformation(
            "Package update: {Id} is at the served content ({Hash}) but its record still says '{Held}'; "
            + "the hold named another candidate and is cleared.", pkg.Id, pkg.ModuleVersion, record.HeldUpdate);
        return accessService.RunAsSystem(() => hub.GetMeshNodeStream(recordPath)
                // Re-checked on the owner's current value: a record that moved keeps its hold.
                .Update<PackageManifest>(current => Ends(current) ? PackageHoldAuthority.WithoutHold(current) : current))
            .Take(1)
            .Select(_ => Unit.Default)
            .DefaultIfEmpty(Unit.Default)
            .Catch((Exception ex) =>
            {
                logger?.LogWarning(ex, "Package update: clearing the stale hold on {Path} failed.", recordPath);
                return Observable.Return(Unit.Default);
            });
    }

    /// <summary>
    /// The candidate this pass lists is not a held update of this record: it is older than what is
    /// installed, or another pass holds a version at least as new (<see cref="PackageHoldAuthority"/>).
    /// Nothing is stamped and nothing is told. Only a note that is stale for EVERY pass — it names a
    /// version older than the installed one — is cleared. Never faults.
    /// </summary>
    private static IObservable<Unit> LeaveTheHold(
        IMessageHub hub, AccessService accessService, string recordPath, PackageManifest pkg, PackageManifest record,
        ILogger? logger)
    {
        logger?.LogInformation(
            "Package update: {Id} — the listed {Candidate} is older than the installed {Installed} or than the version "
            + "another update pass holds ({Held}); no hold is recorded for it.",
            pkg.Id, pkg.ReleasedVersion ?? pkg.Version, PackagePlatformFloorGate.RecordVersionOf(record), record.HeldUpdate ?? "none");
        if (!PackageHoldAuthority.IsStale(record))
            return Observable.Return(Unit.Default);
        return accessService.RunAsSystem(() => hub.GetMeshNodeStream(recordPath)
                .Update<PackageManifest>(current => PackageHoldAuthority.IsStale(current)
                    ? PackageHoldAuthority.WithoutHold(current)
                    : current))
            .Take(1)
            .Select(_ => Unit.Default)
            .DefaultIfEmpty(Unit.Default)
            .Catch((Exception ex) =>
            {
                logger?.LogWarning(ex, "Package update: clearing the stale hold on {Path} failed.", recordPath);
                return Observable.Return(Unit.Default);
            });
    }

    /// <summary>The hold sentence for a sync-owned package whose sync has NOT landed the
    /// candidate yet (pure) — what the record and the fleet view say instead of a silent reminder.</summary>
    /// <param name="pkg">The candidate.</param>
    /// <param name="synced">What the partition's sync sources have landed.</param>
    /// <param name="partition">The target partition.</param>
    internal static string SyncHoldSentence(PackageManifest pkg, SyncedModuleVersions synced, string partition)
    {
        var version = pkg.ReleasedVersion ?? pkg.Version ?? pkg.ModuleVersion ?? "the served version";
        var landed = !synced.Known
            ? "an unknown version (its sync source could not be read)"
            : synced.Versions.TryGetValue(pkg.Id, out var hash) ? hash : "nothing for this module";
        return $"held: {version} — '{partition}' is kept by its sync source, which has landed {landed}, "
            + $"not {pkg.ModuleVersion}; converges when the sync lands it (the seal for this platform)";
    }

    /// <summary>
    /// A sync-owned package whose sync has NOT landed the candidate: stamp the reason on the record
    /// (so the fleet view lists it, with since-when) and raise the once-per-candidate reminder.
    /// </summary>
    private static IObservable<Unit> HoldForSync(
        IMessageHub hub,
        IMeshService meshService,
        AccessService accessService,
        string recordPath,
        PackageManifest pkg,
        PackageManifest record,
        PartitionContentOwnershipVerdict ownership,
        SyncedModuleVersions synced,
        string name,
        string detail,
        (int Changed, int Removed)? delta,
        string provenance,
        ILogger? logger,
        string pass)
    {
        var sentence = SyncHoldSentence(pkg, synced, ownership.Partition);
        PackageManifest Stated(PackageManifest r) => r with
        {
            HeldUpdate = sentence,
            HeldSince = r.HeldSince ?? DateTimeOffset.UtcNow,
            HeldFrom = pass,
        };
        var stamp = string.Equals(record.HeldUpdate, sentence, StringComparison.Ordinal)
            ? Observable.Return(Unit.Default)
            : accessService.RunAsSystem(() => hub.GetMeshNodeStream(recordPath)
                    // Re-checked on the owner's current value: a record that moved, or that another pass
                    // holds for a newer version since this pass read it, keeps what it says.
                    .Update<PackageManifest>(current => PackageDependencyFloorGate.Moved(current, record)
                                                        || !PackageHoldAuthority.MayHold(current, pkg, pass)
                        ? current
                        : Stated(PackagePlatformFloorGate.WithFloorMet(
                            // A met floor hold gives way in this same write, with its ticket and its since-when.
                            PackagePlatformFloorGate.IsFloorHold(current.HeldUpdate)
                                ? PackageHoldAuthority.WithoutHold(current)
                                : current,
                            pkg, DateTimeOffset.UtcNow))))
                .Take(1)
                .Select(_ => Unit.Default)
                .DefaultIfEmpty(Unit.Default)
                .Catch((Exception ex) =>
                {
                    logger?.LogWarning(ex, "Package update: stamping the sync hold on {Path} failed.", recordPath);
                    return Observable.Return(Unit.Default);
                });
        return stamp.SelectMany(_ => Notify(
            hub, meshService, accessService, recordPath, pkg, record with { HeldUpdate = sentence }, SyncOwnedPartitionKind,
            LocalizableText.Keyed(
                $"Update held: {name}",
                "notification.packageUpdate.held.title", ("name", name)),
            LocalizableText.Keyed(
                $"A new build of {name} is available ({detail}), and this package "
                + "is set to update automatically — but it was NOT applied. "
                + ownership.Because + ". Applying it here would leave two writers with "
                + "separate records of one partition (MeshWeaver#4355). " + provenance + ".",
                BodyKey("held", delta),
                ("name", name), ("changed", delta?.Changed), ("removed", delta?.Removed),
                ("because", ownership.Because), ("provenance", provenance)),
            logger));
    }

    /// <summary>
    /// What actually changed, for the reminder's message — computed without re-fetching anything:
    /// the installed side is on the record (<c>InstalledFiles</c>), the candidate side rode in on
    /// the catalog entry (<c>ManifestFiles</c>). <c>null</c> when the file-level delta cannot be
    /// told (one side carries no file list), which is a DIFFERENT sentence, not a zero.
    /// </summary>
    private static (int Changed, int Removed)? DescribeDelta(PackageManifest pkg, PackageManifest record)
    {
        var changed = 0;
        var removed = 0;
        if (record.InstalledFiles is { Count: > 0 } installed && pkg.ManifestFiles is { Count: > 0 } candidate)
        {
            foreach (var (path, hash) in candidate)
                if (!installed.TryGetValue(path, out var old) || !string.Equals(old, hash, StringComparison.Ordinal))
                    changed++;
            foreach (var path in installed.Keys)
                if (!candidate.ContainsKey(path))
                    removed++;
        }

        return changed + removed > 0 ? (changed, removed) : null;
    }

    /// <summary>The English rendering of <see cref="DescribeDelta"/> — the log line, and the
    /// fallback half of the reminder's localizable body.</summary>
    private static string Describe((int Changed, int Removed)? delta)
        => delta is { } d ? $"{d.Changed} file(s) changed, {d.Removed} removed" : "content changed";

    /// <summary>
    /// The catalog key for a reminder body. 🚨 TWO keys per kind, selected by whether the
    /// file-level delta is known — never one key taking a composed <c>{detail}</c> argument: an
    /// English clause spliced into a translated sentence lands as English inside German word order
    /// (Doc/Architecture/Localization, "a conditional clause gets its own key").
    /// </summary>
    private static string BodyKey(string kind, (int Changed, int Removed)? delta)
        => $"notification.packageUpdate.{kind}.body{(delta is null ? "Content" : "Files")}";

    /// <summary>
    /// 🚨 Whether taking <paramref name="pkg"/> would step the install BACK to an older version — which no
    /// unattended pass does (MeshWeaver#10317, the content half of the module lane's
    /// <see cref="ModuleUpdateAction.SkipOlder"/>). It holds while the record was installed from a source this
    /// installation still uses: the pass's own, or a repository it still watches. A record from a source that
    /// is gone was moved by an operator, and what the new source lists is taken, older or not. Versions that
    /// are equal or cannot be ordered decide nothing: the content hash does, as before.
    /// </summary>
    private static bool GoesBack(IMessageHub hub, PackageManifest record, PackageManifest pkg, string pass) =>
        PackageHoldAuthority.StepsBack(record, pkg)
        && (string.IsNullOrEmpty(record.Origin)
            || string.Equals(record.Origin, pass, StringComparison.Ordinal)
            || hub.ServiceProvider.GetService<PluginUpdateWatcher>()?.MayWatch(record.Origin) == true);

    /// <summary>
    /// Leaves the installed version alone and says why, ONCE per install, on the record
    /// (<see cref="PackageManifest.OlderListingSkipped"/>): the safety net reads the same older build every
    /// interval. Never faults.
    /// </summary>
    private static IObservable<Unit> SkipOlder(
        IMessageHub hub, AccessService accessService, string recordPath, PackageManifest pkg, PackageManifest record,
        string sourceRef, string pass, ILogger? logger)
    {
        bool ToSay(PackageManifest r) =>
            r.OlderListingSkipped is null && PackageHoldAuthority.StepsBack(r, pkg);
        if (!ToSay(record))
        {
            logger?.LogDebug("Package update: {Id} — {Skipped}", pkg.Id, record.OlderListingSkipped);
            return Observable.Return(Unit.Default);
        }
        string Sentence(PackageManifest r) =>
            $"skipped: {PackagePlatformFloorGate.RecordVersionOf(pkg)}, listed by {pass} at {sourceRef}, is older than the "
            + $"installed {PackagePlatformFloorGate.RecordVersionOf(r)}; an unattended update never goes back "
            + "(install it by hand to go back)";
        // Logged with the write, not before it: a pass that finds the reason already recorded says nothing.
        string? said = null;
        return accessService.RunAsSystem(() => hub.GetMeshNodeStream(recordPath)
                .Update<PackageManifest>(current =>
                {
                    said = ToSay(current) ? Sentence(current) : null;
                    return said is null ? current : current with { OlderListingSkipped = said };
                }))
            .Take(1)
            .Do(_ =>
            {
                if (said is not null)
                    logger?.LogWarning("Package update: {Id} — {Skipped}", pkg.Id, said);
            })
            .Select(_ => Unit.Default)
            .DefaultIfEmpty(Unit.Default)
            .Catch((Exception ex) =>
            {
                logger?.LogWarning(ex, "Package update: recording the skipped older listing on {Path} failed.", recordPath);
                return Observable.Return(Unit.Default);
            });
    }

    /// <summary>
    /// Reads the record once more right before the install: the decision was taken on an earlier read, and the
    /// boot install, a click or another process may have landed a newer version since. After this point the
    /// installer owns the outcome — refusing its STAMP instead would leave older content under a record that
    /// claims the newer version, which no later pass could see. A read that fails or finds no record decides
    /// nothing (the installer refuses a re-stamp of a removed record itself).
    /// </summary>
    private static IObservable<Unit> ApplyUnlessOvertaken(
        IMessageHub hub, AccessService accessService, string sourceRef, PackageManifest pkg, string recordPath,
        string pass, ILogger? logger, Func<IObservable<Unit>> apply) =>
        hub.ServiceProvider.GetRequiredService<IStorageAdapter>().Read(recordPath, hub.JsonSerializerOptions)
            .Take(1)
            .DefaultIfEmpty(null)
            .Select(n => n?.ContentAs<PackageManifest>(hub.JsonSerializerOptions))
            .Catch((Exception ex) =>
            {
                logger?.LogWarning(ex, "Package update: re-reading {Path} before the install failed.", recordPath);
                return Observable.Return<PackageManifest?>(null);
            })
            .SelectMany(current => current is not null && GoesBack(hub, current, pkg, pass)
                ? SkipOlder(hub, accessService, recordPath, pkg, current, sourceRef, pass, logger)
                : apply());

    /// <summary>
    /// Unattended install of a changed module — reached only for a record that opted in.
    ///
    /// <para>Runs as SYSTEM: there is no user behind a background reaction, and the install writes
    /// nodes. The record's <see cref="PackageManifest.AuthorizedBy"/> principal is what the
    /// commercial-entitlement gate re-checks (#830), so a revoked admin stops the syncing and a
    /// refusal surfaces as a notification rather than a silent skip.</para>
    /// </summary>
    private static IObservable<Unit> Apply(
        IMessageHub hub,
        IMeshService meshService,
        AccessService accessService,
        IPackageSource source,
        string sourceRef,
        PackageManifest pkg,
        PackageManifest record,
        string recordPath,
        string provenance,
        (int Changed, int Removed)? delta,
        ILogger? logger)
    {
        var detail = Describe(delta);
        logger?.LogInformation(
            "Package update: auto-updating {Id} to {Version} ({Detail}); authorized by {Principal}.",
            pkg.Id, pkg.ModuleVersion, detail, record.AuthorizedBy ?? "(nobody)");

        // RunAsSystem, never Observable.Using (#1790): a Using scope opens on the subscribing thread
        // and closes wherever the install terminates, latching the subscriber as System.
        return accessService.RunAsSystem(
                // 🚨 An unattended update RE-STAMPS the existing record and never re-creates one an
                // uninstall removed meanwhile; the record's own hub refuses it while the package is
                // being retired (MeshWeaver.Plugins#5055).
                () => CatalogLayoutAreas.InstallOrUpdate(
                    hub, source, sourceRef, pkg with { WriteIntent = PackageRecordWriteIntent.Restamp }, logger, record.AuthorizedBy))
            .Do(result => logger?.LogInformation(
                "Package update: {Id} auto-updated ({Written} written, {Unchanged} unchanged).",
                pkg.Id, result.Written, result.Unchanged))
            .Select(_ => Unit.Default)
            .Catch((Exception ex) =>
            {
                if (ex is PackageAuthorizationException)
                {
                    logger?.LogWarning(
                        "Package update: auto-update of {Id} REFUSED — {Reason}", pkg.Id, ex.Message);
                    var name = pkg.Name ?? pkg.Id;
                    return Notify(
                        hub, meshService, accessService, recordPath, pkg, record,
                        AuthorizationRequiredKind,
                        LocalizableText.Keyed(
                            $"Update needs a Global Admin: {name}",
                            "notification.packageUpdate.authorizationRequired.title", ("name", name)),
                        LocalizableText.Keyed(
                            $"A new build of {name} is available ({detail}), but it is a "
                            + "commercial package and was not applied automatically. " + ex.Message,
                            BodyKey("authorizationRequired", delta),
                            ("name", name), ("changed", delta?.Changed), ("removed", delta?.Removed),
                            ("reason", ex.Message)),
                        logger);
                }

                logger?.LogWarning(ex,
                    "Package update: auto-update of {Id} failed; the card still offers a manual Update. {Provenance}",
                    pkg.Id, provenance);
                return Observable.Return(Unit.Default);
            });
    }

    /// <summary>The reminder that a changed module is waiting for the user to act.</summary>
    private const string UpdateAvailableKind = "update-available";

    /// <summary>The refusal that an unattended apply needs a global admin to re-authorize it.</summary>
    private const string AuthorizationRequiredKind = "authorization-required";

    /// <summary>
    /// The hold that an unattended apply declined because the target partition's content is kept by
    /// a sync source, not by the installer (<see cref="PartitionContentOwnership"/>, #4355). A
    /// distinct kind so it is idempotent per candidate on its OWN marker and is never folded into
    /// the plain "update available" reminder — the two say different things to an administrator:
    /// one is "press Update", the other is "this package will not auto-update here, and why".
    /// </summary>
    private const string SyncOwnedPartitionKind = "sync-owned-partition";

    /// <summary>
    /// The refusal that an install record naming no origin cannot be bound, because two or more
    /// watched repositories list the package (MeshWeaver#6526). Its own kind: it says "install it
    /// again from the right repository", never "press Update".
    /// </summary>
    private const string OriginAmbiguousKind = "origin-ambiguous";

    /// <summary>
    /// Raises a system notification on the install record — the user-visible surface of an update
    /// reminder, and of a refusal, which must never be a silent skip.
    ///
    /// <para>🚨 <b>A reminder is a STATE, not an event, and this method is what makes it behave
    /// like one</b> (Systemorph/MeshWeaver#3213). The reconciler re-decides on every poll, so
    /// without the two guards below one package with a pending update mints a new bell row per
    /// poll, forever — measured on memex-cloud as 124 of the newest 200 notifications, two
    /// packages accounting for over half of everything the mesh had written in four days. Both
    /// guards are needed, and each one alone still duplicates:</para>
    ///
    /// <para>🚨 <b>Addressed to the PLATFORM</b> (<see cref="NotificationService.PlatformAddressee"/>),
    /// not to the install record's partition. Only a platform admin can apply a plugin update — the
    /// refusal this same method raises says so in as many words ("Update needs a Global Admin") — so
    /// an ordinary reader of the catalog can do nothing with it. Before the addressed model it landed
    /// at <c>Plugins/{package}/_Notification/{id}</c>, visible to everyone who could read the plugin
    /// record (Systemorph/MeshWeaver#3156 §2). The install record stays the CLICK TARGET, which is
    /// what <c>targetNodePath</c> carries.</para>
    /// <list type="number">
    ///   <item><b>A satisfiable silence gate.</b> The content-identity gate in
    ///     <see cref="Decide"/> asks "is the candidate installed?" — self-silencing on the
    ///     <c>AutoUpdate</c> path (the apply advances the record) and UNSATISFIABLE here, because
    ///     the reminder installs nothing by design. So the notify path carries its own marker,
    ///     <see cref="PackageManifest.NotifiedModuleVersion"/>, which answers the question it
    ///     actually needs: "have I already told them about THIS candidate?". Writing it is what
    ///     makes the gate become true — which is precisely what the version comparison could
    ///     never do here.</item>
    ///   <item><b>A deterministic identity to be idempotent on.</b> Marker or no marker, the
    ///     reconcile runs from several entry points (boot, a feed read draining a deferral, a
    ///     build webhook) that can overlap, and the marker write can fail. Keying the notification
    ///     on (record, kind, candidate version) makes any such repeat land on the SAME node as an
    ///     idempotent upsert instead of a new row, so the worst case is a refreshed bell rather
    ///     than an unbounded one.</item>
    /// </list>
    ///
    /// <para>The gate sits HERE and not before <see cref="Apply"/>: an unattended apply must keep
    /// retrying every poll so a restored admin grant heals itself. It is only the TELLING that is
    /// once per candidate.</para>
    /// </summary>
    private static IObservable<Unit> Notify(
        IMessageHub hub,
        IMeshService meshService,
        AccessService accessService,
        string recordPath,
        PackageManifest pkg,
        PackageManifest record,
        string kind,
        LocalizableText title,
        LocalizableText body,
        ILogger? logger)
    {
        // Decide() has already refused an empty candidate hash, so this is a real content identity.
        var candidate = pkg.ModuleVersion!;

        // ── Guard 1: already told them about this exact candidate ⇒ stay silent, write nothing ──
        if (string.Equals(record.NotifiedModuleVersion, candidate, StringComparison.Ordinal))
            return Observable.Return(Unit.Default);

        // RunAsSystem, never Observable.Using (#1790): the install-records partition is
        // System-owned, and Rx would otherwise leave the subscribing thread latched as System.
        return accessService
            .RunAsSystem(() => NotificationService
                // ── Guard 2: one node per (record, kind, candidate) ──────────────────────────
                .CreateLocalizableNotification(
                    meshService, recordPath, title, body,
                    NotificationType.System, targetNodePath: recordPath,
                    // Addressed to the PLATFORM: only a platform admin can apply a plugin
                    // update, so an ordinary catalog reader can do nothing with this. The
                    // install record stays the click target (targetNodePath above).
                    recipient: NotificationService.PlatformAddressee,
                    identity: $"package-update|{kind}|{candidate}")
                // Mark AFTER the bell, never before: a marker written first and a notification
                // that then failed would silence the reminder permanently, whereas a bell written
                // first and a marker that then failed costs one repeat — which guard 2 absorbs
                // into the same node.
                //
                // The TYPED overload, and the lambda reads the CURRENT record rather than the
                // snapshot this pass started from: the write is an RFC 7396 merge patch the owning
                // hub applies to its own state, so only `notifiedModuleVersion` travels and a
                // concurrent install's fields are not clobbered.
                .SelectMany(_ => hub.GetMeshNodeStream(recordPath)
                    .Update<PackageManifest>(current => current with { NotifiedModuleVersion = candidate })))
            .Select(_ => Unit.Default)
            .Catch((Exception ex) =>
            {
                logger?.LogWarning(ex,
                    "Package update: raising the notification for {Id} failed.", pkg.Id);
                return Observable.Return(Unit.Default);
            });
    }
}
