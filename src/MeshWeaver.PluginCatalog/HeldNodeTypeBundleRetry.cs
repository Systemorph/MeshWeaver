using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Linq;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// 🚨 <b>A bake that lands AFTER its source is adopted when it lands</b>: the registry
/// reconcile's held-NodeType lane.
///
/// <para><b>The shape, as measured</b> (an enterprise client's test instance, 2026-10-18). A
/// repository merged a change to one NodeType at 06:52Z. The registry reconcile landed the new
/// SOURCE at 06:56Z. The bake for this framework identity was not published yet, so the bundle
/// that named the type carried the previous source fingerprint. It was declined (#2813). Because
/// the instance only uses prebuilt bytes, the type went into a delivery hold and kept serving its
/// last build. That is correct. The bake was published at 07:43Z. After that nothing asked again,
/// and the type stayed held for the life of the process:</para>
/// <list type="bullet">
///   <item>the hold lifts only on a source change or on a release request "after the rebake"
///   (<c>PrebuiltAssemblySeeder.UntrackedPartitionParkReason</c>), and no component issued that
///   request;</item>
///   <item>the content lane's identity gate compares <c>ModuleVersion</c>, a hash over the
///   SOURCE. A rebake does not move it, so every later pass read the package as up to date;</item>
///   <item>the module lane (<c>ReconcileModules</c>) visits only packages that declare a compiled
///   module;</item>
///   <item>a registry-fed published root is the snapshot <c>bundle-fetch</c> pulled when the pod
///   started, and the seal-arrival trigger listens for announcements that only the fleet's own
///   instances receive.</item>
/// </list>
///
/// <para><b>The repair follows the registry's own index, on every reconcile pass.</b> The
/// boot pass, every module-published broadcast and every safety-net tick re-read the bundle index
/// anyway. On each pass, this lane asks the index about every package that has a NodeType in a
/// delivery hold (<see cref="NodeTypeLiveRecordCensus.AwaitingBundle"/>). When the bundle the
/// index advertises for that package differs from the one this process last tried, it adopts the
/// bundle through <see cref="PluginBundleClient.Adopt"/>. That is the same download and the same
/// per-assembly gates as an install, so a bundle whose fingerprint still disagrees is declined by
/// name exactly as before, and the hold stands. A bundle that matches is adopted, the record names
/// the new bytes, and the hold lifts. No timer or poll is added, and nothing is compiled.</para>
///
/// <para><b>Bounded.</b> A package is downloaded again only when the index names a different
/// bundle for it (by its digest-addressed artifact, else by version and URL), when the registry's
/// BYTES behind an unchanged reference changed (below), or when <see cref="ReattemptAfter"/> has
/// passed since the last attempt. A pass with nothing held costs one in-memory read.</para>
///
/// <para>🚨 <b>A rebake under the SAME version is a new bundle too</b> (measured on an enterprise
/// client's test instance, 2026-11-30). A registry that pushes no OCI artifact — every one, while no
/// host implements <see cref="IPublicationArtifacts"/> — advertises a bundle by version and URL only,
/// and a rebake of the same package version moves neither. The source of an Underwriting 4.8.0
/// landed at 03:15Z, the bundle then served (baked from the previous commit) was declined, and the
/// matching bake of 4.8.0 was registered at 03:30Z under the same version and URL: the key read as
/// "already tried", so the hold stood for <see cref="ReattemptAfter"/>. The HTTP route's archive
/// is content-addressed and stated with a strong <c>ETag</c>, so the attempt records that tag, and a
/// pass with an unchanged reference asks the route CONDITIONALLY which bytes it serves now
/// (<see cref="PluginBundleClient.CurrentBytesTag"/>): unchanged bytes are a 304 with nothing sent
/// and nothing re-judged; changed bytes are downloaded once, kept, and adopted.</para>
///
/// <para>🚨 <b>A miss another replica resolved</b> (#9874). The records are shared by every replica and
/// <see cref="BundleAdoptionLedger"/> belongs to one process. When one replica adopts a bundle the hold
/// lifts for all, so the other replicas no longer had a held type to retry for and reported their old
/// miss for the life of the process. A pass therefore also asks once more for a package whose latest
/// attempt here was partial, or whose bytes did not arrive (#10306), and whose records are settled now
/// (<see cref="NodeTypeLiveRecordCensus.SettledPartitions"/>). The adoption answers "already served" for
/// a build the records name and replaces the miss; a genuine miss stays one. At most ONE such attempt
/// per state of the package's records, decided from memory: a pass with nothing due reads nothing.
/// A package with NO NodeType record has nothing that could still settle, so it counts as settled;
/// it used to be left out, and a download that failed at boot stayed its miss until the restart.</para>
///
/// <para>🚨 <b>A package the INDEX did not offer</b> (#9874). A registry that did not list the package,
/// or whose index was built for another framework, answered about ITSELF, and that answer changes when
/// the registry is rolled or publishes. Such a miss is held against the index on every pass and asked
/// for as soon as the index offers the package; until then it stays a miss and nothing is
/// downloaded.</para>
/// </summary>
public sealed class HeldNodeTypeBundleRetry
{
    /// <summary>How long an unchanged advertised bundle is trusted to be the one already tried.</summary>
    public static readonly TimeSpan ReattemptAfter = TimeSpan.FromHours(6);

    private readonly ConcurrentDictionary<string, Attempt> attempts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Per package: the state of its records a resolved-elsewhere attempt was made for, and
    /// whether that attempt judged any bytes (a failed transfer did not, so the next pass asks again).</summary>
    private readonly ConcurrentDictionary<string, CaughtUp> caughtUp = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>One attempt for a miss whose records settled.</summary>
    /// <param name="Records">The stamp of the package's records it was made for.</param>
    /// <param name="Judged">Whether the question was answered for that state.</param>
    internal sealed record CaughtUp(string Records, bool Judged);

    /// <summary>
    /// The bound on ONE package's adoption — the neighbouring module lane's
    /// (<see cref="RegistryUpdateReconciler.PerPackageAdoptBudget"/>). The packages run as one
    /// sequential <c>Concat</c> on the reconciler's single lane, so an adoption that never answers
    /// (a seed waiting on a NodeType stream, an assembly-store write) would otherwise stall every
    /// later package and every later pass. Settable for a test only.
    /// </summary>
    internal TimeSpan AdoptBudget { get; init; } = RegistryUpdateReconciler.PerPackageAdoptBudget;

    /// <summary>One adoption this process made for one package from one registry.</summary>
    /// <param name="BundleKey">The advertised bundle it tried (<see cref="BundleKeyOf"/>).</param>
    /// <param name="At">When.</param>
    public sealed record Attempt(string BundleKey, DateTimeOffset At)
    {
        /// <summary>
        /// The registry's strong <c>ETag</c> for the bytes that attempt judged, when they came over the
        /// HTTP route and the registry stated one — what tells a rebake under an unchanged
        /// <see cref="BundleKey"/> from the bytes already tried. Null for an OCI artifact (its digest
        /// is the key) and for a registry that states no tag: then only the key and
        /// <see cref="ReattemptAfter"/> decide, as before.
        /// </summary>
        public string? BytesTag { get; init; }
    }

    /// <summary>One package this pass adopts again, and why.</summary>
    /// <param name="Package">The package id.</param>
    /// <param name="BundleKey">The advertised bundle.</param>
    /// <param name="HeldTypes">The held NodeType paths of that package.</param>
    /// <param name="Because">Why now.</param>
    public sealed record Retry(string Package, string BundleKey, ImmutableArray<string> HeldTypes, string Because)
    {
        /// <summary>The advertised bundle itself — what the attempt's bytes tag is read for.</summary>
        public PluginBundleClient.BundleRef? Bundle { get; init; }
    }

    /// <summary>
    /// The advertised bundle as one comparable key: the digest-addressed artifact when the registry
    /// names one (it moves with every rebake), else version and URL. Pure.
    /// </summary>
    /// <param name="bundle">The index entry.</param>
    public static string BundleKeyOf(PluginBundleClient.BundleRef bundle)
        => bundle.Artifact is { Length: > 0 } artifact
            ? artifact
            : $"{bundle.Version}|{bundle.Url}";

    /// <summary>
    /// 🚨 THE DECISION, pure: which packages this pass adopts again. For each package of a held
    /// type that the index advertises: when nothing was tried for it yet, when the advertised bundle
    /// differs from the one tried, or when the last attempt is older than
    /// <paramref name="reattemptAfter"/>. A package the index does not advertise is not retried:
    /// there is nothing to adopt, and the install lane already names that miss.
    /// </summary>
    /// <param name="heldTypePaths">NodeType paths in a delivery hold.</param>
    /// <param name="advertised">The index's bundles.</param>
    /// <param name="lastAttempt">What this process last tried per package, from THIS registry.</param>
    /// <param name="now">The clock.</param>
    /// <param name="reattemptAfter">How long an unchanged bundle counts as already tried.</param>
    public static ImmutableArray<Retry> Plan(
        IEnumerable<string> heldTypePaths,
        IEnumerable<PluginBundleClient.BundleRef> advertised,
        Func<string, Attempt?> lastAttempt,
        DateTimeOffset now,
        TimeSpan reattemptAfter)
        => Plan(heldTypePaths, advertised, lastAttempt, now, reattemptAfter, _ => null);

    /// <summary>
    /// The decision with the registry's CURRENT bytes tag per package
    /// (<paramref name="currentBytesTag"/>, from <see cref="PluginBundleClient.CurrentBytesTag"/>):
    /// besides the rules above, a package is retried when its reference is unchanged but the bytes
    /// behind it are not — the attempt's <see cref="Attempt.BytesTag"/> and the registry's current tag
    /// differ. A null on either side is "not known" and decides nothing. Pure.
    /// </summary>
    /// <param name="heldTypePaths">NodeType paths in a delivery hold.</param>
    /// <param name="advertised">The index's bundles.</param>
    /// <param name="lastAttempt">What this process last tried per package, from THIS registry.</param>
    /// <param name="now">The clock.</param>
    /// <param name="reattemptAfter">How long an unchanged bundle counts as already tried.</param>
    /// <param name="currentBytesTag">The registry's tag for the package's advertised bytes now, or null.</param>
    public static ImmutableArray<Retry> Plan(
        IEnumerable<string> heldTypePaths,
        IEnumerable<PluginBundleClient.BundleRef> advertised,
        Func<string, Attempt?> lastAttempt,
        DateTimeOffset now,
        TimeSpan reattemptAfter,
        Func<string, string?> currentBytesTag)
    {
        ArgumentNullException.ThrowIfNull(heldTypePaths);
        ArgumentNullException.ThrowIfNull(advertised);
        ArgumentNullException.ThrowIfNull(lastAttempt);
        ArgumentNullException.ThrowIfNull(currentBytesTag);

        var byPackage = heldTypePaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => (Package: RegistryShippedBuildSource.PackageOf(p), Path: p))
            .Where(x => x.Package is not null)
            .GroupBy(x => x.Package!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.Select(x => x.Path).Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal).ToImmutableArray(),
                StringComparer.OrdinalIgnoreCase);
        if (byPackage.Count == 0)
            return [];

        var bundles = advertised
            .Where(b => b is not null && !string.IsNullOrWhiteSpace(b.Plugin))
            .GroupBy(b => b.Plugin, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var plan = ImmutableArray.CreateBuilder<Retry>();
        foreach (var (package, held) in byPackage.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (!bundles.TryGetValue(package, out var bundle))
                continue;
            var key = BundleKeyOf(bundle);
            var last = lastAttempt(package);
            string? because = last switch
            {
                null => "no bundle was tried for it in this process yet",
                _ when !string.Equals(last.BundleKey, key, StringComparison.Ordinal) =>
                    $"the registry now advertises {key}, not {last.BundleKey} as tried at {last.At:u}",
                _ when last.BytesTag is { } tried && currentBytesTag(package) is { } current
                       && !string.Equals(tried, current, StringComparison.Ordinal) =>
                    $"the registry serves new bytes under the unchanged reference {key} (tag {current}, "
                    + $"not {tried} as tried at {last.At:u}) — a rebake of the same version",
                _ when now - last.At >= reattemptAfter =>
                    $"the bundle tried at {last.At:u} is unchanged, but {reattemptAfter.TotalHours:0.#} h have passed",
                _ => null,
            };
            if (because is not null)
                plan.Add(new Retry(package, key, held, because) { Bundle = bundle });
        }
        return plan.ToImmutable();
    }

    /// <summary>
    /// Whether this pass must ask the registry which bytes it serves for <paramref name="bundle"/>
    /// before it can decide: the reference is unchanged since an attempt that recorded a bytes tag,
    /// within <paramref name="reattemptAfter"/>, and the bundle names no OCI artifact (whose digest
    /// would already have moved). Every other case is decided by <see cref="Plan(IEnumerable{string},
    /// IEnumerable{PluginBundleClient.BundleRef}, Func{string, Attempt}, DateTimeOffset, TimeSpan)"/>
    /// without a request. Pure.
    /// </summary>
    /// <param name="bundle">The index entry.</param>
    /// <param name="last">What this process last tried for that package, or null.</param>
    /// <param name="now">The clock.</param>
    /// <param name="reattemptAfter">How long an unchanged bundle counts as already tried.</param>
    public static bool NeedsBytesProbe(
        PluginBundleClient.BundleRef bundle, Attempt? last, DateTimeOffset now, TimeSpan reattemptAfter)
        => bundle.Artifact is not { Length: > 0 }
           && last is { BytesTag: { Length: > 0 } }
           && string.Equals(last.BundleKey, BundleKeyOf(bundle), StringComparison.Ordinal)
           && now - last.At < reattemptAfter;

    /// <summary>The held NodeType paths the live census names, or empty when no census was taken
    /// on this replica (a host without the pre-warm's standing catalog subscription).</summary>
    /// <param name="hub">The mesh hub.</param>
    public static ImmutableArray<string> HeldTypes(IMessageHub hub)
        => hub.ServiceProvider.GetService<NodeTypeBakeReportRegistry>()?.LiveRecords?.AwaitingBundle
           ?? ImmutableArray<string>.Empty;

    /// <summary>
    /// 🚨 THE DECISION for a miss another replica may have resolved, pure (#9874, #10306): the packages
    /// whose latest attempt against <paramref name="registryUrl"/> adopted only part of the bundle or
    /// never got its bytes, whose records are all settled now, and that were not asked about in this
    /// state of the records. An attempt whose transfer failed is asked again. A package the index did not
    /// offer (<see cref="IsIndexAnswer"/>) is planned on every pass, and the caller holds it against the
    /// index. The other kinds of miss are the registry's answer about the bundle itself, which a record
    /// cannot change.
    /// </summary>
    /// <param name="misses">The packages whose latest attempt still misses (<see cref="BundleAdoptionLedger.Misses"/>).</param>
    /// <param name="registryUrl">The registry this pass asks.</param>
    /// <param name="settledStampOf">Package → stamp of its records, null while one is unsettled
    /// (<see cref="NodeTypeLiveRecordCensus.SettledStampOf"/>).</param>
    /// <param name="last">What was last asked for a package in this lane.</param>
    internal static ImmutableArray<(string Package, string Records)> PlanCaughtUp(
        IEnumerable<BundleAdoptionOutcome> misses,
        string registryUrl,
        Func<string, string?> settledStampOf,
        Func<string, CaughtUp?> last)
        => misses
            .Where(m => string.Equals(m.Registry.TrimEnd('/'), registryUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            .SelectMany(m => settledStampOf(m.PluginId) is { } records
                             && IsDue(m, records, last(m.PluginId))
                ? [(m.PluginId, records)]
                : ImmutableArray<(string, string)>.Empty)
            .ToImmutableArray();

    private static bool IsDue(BundleAdoptionOutcome miss, string records, CaughtUp? last)
        => last is { Judged: false }
           || IsIndexAnswer(miss.Kind)
           || (miss.Kind is BundleAdoptionKind.FetchFailed or BundleAdoptionKind.NotServed
               || miss.Kind is BundleAdoptionKind.Adopted && miss.Adopted < miss.Offered)
              && !string.Equals(last?.Records, records, StringComparison.Ordinal);

    /// <summary>Whether the miss came from the registry's index alone: no bundle was asked for.</summary>
    private static bool IsIndexAnswer(BundleAdoptionKind kind)
        => kind is BundleAdoptionKind.NotAdvertised or BundleAdoptionKind.FrameworkDeclined;

    /// <summary>
    /// One pass for one registry: plan from the census and the index, then adopt each planned
    /// package in turn. Emits how many assemblies were adopted. Never faults: an index that cannot
    /// be read and a failed adoption are logged, and the next pass asks again.
    /// </summary>
    /// <param name="hub">The mesh hub.</param>
    /// <param name="bundles">The registry's bundle client for this pass.</param>
    /// <param name="registryUrl">The registry, which keys the attempts.</param>
    /// <param name="registryName">For log copy.</param>
    /// <param name="installedPackages">Package ids served by this registry — only those are asked.</param>
    /// <param name="logger">Where the outcome is said.</param>
    public IObservable<int> Run(
        IMessageHub hub,
        PluginBundleClient bundles,
        string registryUrl,
        string registryName,
        IReadOnlyCollection<string> installedPackages,
        ILogger? logger)
        => RunHeld(hub, bundles, registryUrl, registryName, installedPackages, logger)
            // After the held types, so a package this pass just adopted in full is no miss any more.
            .SelectMany(adopted => RunCaughtUp(hub, bundles, registryUrl, registryName, installedPackages, logger)
                .Select(more => adopted + more));

    /// <summary>The misses another replica may have resolved (<see cref="PlanCaughtUp"/>): one more
    /// adoption each, through the same gates. Never faults; emits once.</summary>
    private IObservable<int> RunCaughtUp(
        IMessageHub hub, PluginBundleClient bundles, string registryUrl, string registryName,
        IReadOnlyCollection<string> installedPackages, ILogger? logger)
        => Observable.Defer(() =>
        {
            var ledger = hub.ServiceProvider.GetService<BundleAdoptionLedger>();
            var census = hub.ServiceProvider.GetService<NodeTypeBakeReportRegistry>()?.LiveRecords;
            var storage = hub.ServiceProvider.GetService<IStorageAdapter>();
            if (ledger is null || census is null || storage is null)
                return Observable.Return(0);
            var served = installedPackages.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
            var misses = ledger.Misses;
            var due = PlanCaughtUp(misses, registryUrl, census.SettledStampOf,
                    package => caughtUp.GetValueOrDefault(Key(registryUrl, package)))
                .Where(x => served.Contains(x.Package))
                .ToImmutableArray();
            if (due.IsEmpty)
                return Observable.Return(0);
            var unoffered = misses.Where(m => IsIndexAnswer(m.Kind)).Select(m => m.PluginId)
                .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
            return bundles.PassIndex()
                .Take(1)
                .SelectMany(index => due
                    // Still not offered: nothing was judged, so nothing is recorded and the next pass looks again.
                    .Where(x => !unoffered.Contains(x.Package) || Offers(index, x.Package))
                    .Select(x => CatchUpOne(
                        hub, bundles, storage, registryUrl, registryName, x.Package, x.Records,
                        (index.Bundles ?? []).FirstOrDefault(b =>
                            string.Equals(b?.Plugin, x.Package, StringComparison.OrdinalIgnoreCase)),
                        logger))
                    .ToObservable()
                    .Concat()
                    .Sum())
                .Catch((Exception ex) =>
                {
                    logger?.LogWarning(ex,
                        "[RegistryUpdate] {Name}: {Count} package(s) this process adopted only in part could not be "
                        + "asked for again — the next pass asks.", registryName, due.Length);
                    return Observable.Return(0);
                });
        });

    private static bool Offers(PluginBundleClient.BundleIndex index, string package)
        => PrebuiltAssemblySeeder.DeclineReason(index.FrameworkMvid) is null
           && (index.Bundles ?? []).Any(b => string.Equals(b?.Plugin, package, StringComparison.OrdinalIgnoreCase));

    private IObservable<int> CatchUpOne(
        IMessageHub hub, PluginBundleClient bundles, IStorageAdapter storage, string registryUrl,
        string registryName, string package, string records, PluginBundleClient.BundleRef? bundle, ILogger? logger)
    {
        var key = Key(registryUrl, package);
        // The state is the one the PLAN saw: a record that moves while the bytes are judged is a new
        // state, and the next pass asks for it.
        if (bundle is null)
        {
            caughtUp[key] = new CaughtUp(records, Judged: true);
            return Observable.Return(0);
        }
        // The installed-package boundary, as for a held type (RunHeld). Read once per state of the
        // records: a transfer that keeps failing costs a request per pass, never a database read.
        var knownInstalled = caughtUp.TryGetValue(key, out var last)
                             && last is { Judged: false } && string.Equals(last.Records, records, StringComparison.Ordinal);
        return (knownInstalled
                ? Observable.Return(true)
                : storage.Read($"{PackageInstaller.InstalledPartition}/{package}", hub.JsonSerializerOptions)
                    .Take(1)
                    .Select(record => record is not null)
                    .DefaultIfEmpty(false))
            .SelectMany(installed =>
            {
                if (!installed)
                {
                    caughtUp[key] = new CaughtUp(records, Judged: true);
                    return Observable.Return(0);
                }
                var retry = new Retry(package, BundleKeyOf(bundle), [],
                    "its NodeType records name settled builds, or the index offers it now, since the incomplete adoption here") { Bundle = bundle };
                return AdoptOne(hub, bundles, registryUrl, registryName, retry, logger)
                    // Settle records an attempt whose bytes were judged and REMOVES the package's entry when
                    // the transfer failed, so an earlier judged attempt cannot answer for this one.
                    .Do(_ => caughtUp[key] = new CaughtUp(records, Judged: attempts.ContainsKey(key)));
            });
    }

    private IObservable<int> RunHeld(
        IMessageHub hub, PluginBundleClient bundles, string registryUrl, string registryName,
        IReadOnlyCollection<string> installedPackages, ILogger? logger)
        => Observable.Defer(() =>
        {
            var served = installedPackages.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
            var held = HeldTypes(hub)
                .Where(p => RegistryShippedBuildSource.PackageOf(p) is { } package && served.Contains(package))
                .ToImmutableArray();
            if (held.IsEmpty)
                return Observable.Return(0);

            // 🚨 The installed-package boundary: a package is adopted only when THIS mesh holds its
            // install record (Plugins/{package}), as RegistryShippedBuildSource.ReadPackage requires.
            // The full-feed caller passes every package the registry SERVES and the broadcast caller
            // passes the announced id, so without this a local NodeType held in a partition that
            // happens to share an advertised-but-uninstalled package's id would make this lane adopt
            // that package's assemblies as System. No storage adapter ⇒ nothing is known installed.
            var storage = hub.ServiceProvider.GetService<IStorageAdapter>();
            if (storage is null)
                return Observable.Return(0);
            var packages = held
                .Select(p => RegistryShippedBuildSource.PackageOf(p)!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToImmutableArray();
            return packages.ToObservable()
                .SelectMany(package => storage
                    .Read($"{PackageInstaller.InstalledPartition}/{package}", hub.JsonSerializerOptions)
                    .Take(1)
                    .Select(record => (package, installed: record is not null))
                    .DefaultIfEmpty((package, installed: false)))
                .Where(x => x.installed)
                .Select(x => x.package)
                .ToList()
                .SelectMany(installed =>
                {
                    var installedSet = installed.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
                    var installedHeld = held
                        .Where(p => installedSet.Contains(RegistryShippedBuildSource.PackageOf(p)!))
                        .ToImmutableArray();
                    return installedHeld.IsEmpty
                        ? Observable.Return(0)
                        : PlanAndAdopt(hub, bundles, registryUrl, registryName, installedHeld, logger);
                })
                .Catch((Exception ex) =>
                {
                    logger?.LogWarning(ex,
                        "[RegistryUpdate] {Name}: the install records of the {Count} NodeType(s) held for a "
                        + "bundle could not be read — the next pass asks again.", registryName, held.Length);
                    return Observable.Return(0);
                });
        });

    private IObservable<int> PlanAndAdopt(
        IMessageHub hub, PluginBundleClient bundles, string registryUrl, string registryName,
        ImmutableArray<string> held, ILogger? logger)
        => Observable.Defer(() =>
        {
            // The index snapshot the adoption below reads too (PassIndex): planning from a fresh read
            // could plan bundle B, record B as tried and download the A an earlier lane of this pass
            // cached — and then suppress B for ReattemptAfter.
            return bundles.PassIndex()
                .Take(1)
                .SelectMany(index => ProbeBytes(bundles, registryUrl, registryName, held, index, logger)
                    .Select(current => (index, current)))
                .SelectMany(x =>
                {
                    var (index, current) = x;
                    var plan = Plan(
                        held, index.Bundles ?? [],
                        package => attempts.TryGetValue(Key(registryUrl, package), out var a) ? a : null,
                        DateTimeOffset.UtcNow, ReattemptAfter,
                        package => current.TryGetValue(package, out var tag) ? tag : null);
                    if (plan.IsEmpty)
                    {
                        logger?.LogDebug(
                            "[RegistryUpdate] {Name}: {Count} NodeType(s) are held for a bundle, and the index "
                            + "advertises nothing new for their packages — the holds stand.",
                            registryName, held.Length);
                        return Observable.Return(0);
                    }
                    return plan
                        .Select(retry => AdoptOne(hub, bundles, registryUrl, registryName, retry, logger))
                        .ToObservable()
                        .Concat()
                        .Sum();
                })
                .Catch((Exception ex) =>
                {
                    logger?.LogWarning(ex,
                        "[RegistryUpdate] {Name}: the bundle index could not be read for the {Count} NodeType(s) "
                        + "held for a bundle — the next pass asks again.", registryName, held.Length);
                    return Observable.Return(0);
                });
        });

    /// <summary>
    /// The registry's current bytes tag for each held package whose decision needs one
    /// (<see cref="NeedsBytesProbe"/>), asked one package at a time, each bounded by
    /// <see cref="AdoptBudget"/>. A probe that fails or states no tag is simply absent from the map —
    /// "not known", so the package is decided as before. Never faults; emits once.
    /// </summary>
    private IObservable<ImmutableDictionary<string, string>> ProbeBytes(
        PluginBundleClient bundles, string registryUrl, string registryName, ImmutableArray<string> held,
        PluginBundleClient.BundleIndex index, ILogger? logger)
        => Observable.Defer(() =>
        {
            var now = DateTimeOffset.UtcNow;
            var packages = held
                .Select(p => RegistryShippedBuildSource.PackageOf(p))
                .OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
            var probes = (index.Bundles ?? [])
                .Where(b => b is not null && !string.IsNullOrWhiteSpace(b.Plugin) && packages.Contains(b.Plugin))
                .GroupBy(b => b.Plugin, StringComparer.OrdinalIgnoreCase)
                // The SAME pick Plan makes (its ToDictionary(g => g.First())): the bundle probed is
                // the bundle judged, so a tag never describes bytes Plan does not decide about.
                .Select(g => g.First())
                .Where(b => NeedsBytesProbe(
                    b, attempts.TryGetValue(Key(registryUrl, b.Plugin), out var a) ? a : null, now, ReattemptAfter))
                .ToImmutableArray();
            if (probes.IsEmpty)
                return Observable.Return(ImmutableDictionary<string, string>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase));
            return probes
                .Select(bundle => bundles.CurrentBytesTag(bundle.Plugin, bundle.Version)
                    .Take(1)
                    .Timeout(AdoptBudget)
                    .Select(tag => (bundle.Plugin, Tag: tag))
                    .DefaultIfEmpty((bundle.Plugin, Tag: null))
                    .Catch((Exception ex) =>
                    {
                        logger?.LogInformation(
                            "[RegistryUpdate] {Name}: asking which bytes {Package}@{Version} serves now failed "
                            + "({Cause}) — decided by its reference alone on this pass.",
                            registryName, bundle.Plugin, bundle.Version, ex.Message);
                        return Observable.Return((bundle.Plugin, Tag: (string?)null));
                    }))
                .ToObservable()
                .Concat()
                .Aggregate(
                    ImmutableDictionary<string, string>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase),
                    (map, probe) => probe.Tag is { } tag ? map.SetItem(probe.Plugin, tag) : map);
        });

    /// <summary>
    /// 🚨 A held type's bundle comes from the registry's SEALED download first
    /// (<see cref="PluginBundleClient.AdoptSealed"/>, fb-692a83c7): on the registry's own lane the
    /// ordinary route serves the registry's own fingerprint-less build, which can never lift a
    /// <c>StaleAdopted</c> hold. Only when the registry serves nothing sealed for the package — or
    /// predates the route — is the ordinary route taken, exactly as before.
    /// </summary>
    internal static IObservable<int> AdoptHeld(PluginBundleClient bundles, Retry retry)
        => retry.Bundle is { Version.Length: > 0 } bundle
            ? bundles.AdoptSealed(retry.Package, bundle.Version)
                .Take(1)
                .DefaultIfEmpty(null)
                .SelectMany(sealedAdopted => sealedAdopted is { } adopted
                    ? Observable.Return(adopted)
                    : bundles.Adopt(retry.Package))
            : bundles.Adopt(retry.Package);

    private IObservable<int> AdoptOne(
        IMessageHub hub, PluginBundleClient bundles, string registryUrl, string registryName, Retry retry,
        ILogger? logger)
        => Observable.Defer(() =>
        {
            var key = Key(registryUrl, retry.Package);
            var ledger = hub.ServiceProvider.GetService<BundleAdoptionLedger>();
            var before = LastOutcome(ledger, registryUrl, retry.Package);
            if (retry.HeldTypes.IsEmpty)
                logger?.LogInformation(
                    "[RegistryUpdate] {Name}: {Package} was not adopted in full here — asking for its bundle "
                    + "{Bundle} once more, because {Because}.",
                    registryName, retry.Package, retry.BundleKey, retry.Because);
            else
                logger?.LogInformation(
                    "[RegistryUpdate] {Name}: {Package} has {Count} NodeType(s) held for a bundle ({Types}) — "
                    + "adopting its advertised bundle {Bundle} again, because {Because}.",
                    registryName, retry.Package, retry.HeldTypes.Length, string.Join(", ", retry.HeldTypes.Take(8)),
                    retry.BundleKey, retry.Because);
            // Infrastructure adoption: the reconcile pass carries no caller identity, and the seed's
            // NodeType record stamps (the write that lifts a hold) must be authorized — System, as
            // every other adoption the reconciler and the install lane run.
            return hub.ServiceProvider.GetService<AccessService>().RunAsSystem(() => AdoptHeld(bundles, retry))
                .Take(1)
                .DefaultIfEmpty(0)
                .Timeout(AdoptBudget)
                .Do(adopted =>
                {
                    Settle(key, retry, ledger, registryUrl, before, fault: null, registryName, logger,
                        BytesTagOf(bundles, retry));
                    logger?.LogInformation(
                        "[RegistryUpdate] {Name}: {Package}: adopted {Adopted} assembly(ies) from {Bundle} for the "
                        + "held NodeType(s). A type whose bytes still disagree with its source stays held, and "
                        + "its own record says why.",
                        registryName, retry.Package, adopted, retry.BundleKey);
                })
                .Catch((Exception ex) =>
                {
                    // Unreadable bytes WERE judged (not a transfer fault — IsTransferFault), so their
                    // tag is recorded too; a transfer fault is not recorded at all, whatever the tag.
                    Settle(key, retry, ledger, registryUrl, before, ex, registryName, logger, BytesTagOf(bundles, retry));
                    logger?.LogWarning(ex,
                        "[RegistryUpdate] {Name}: adopting {Package}'s bundle {Bundle} for its held NodeType(s) "
                        + "failed — the holds stand; a later pass asks again. Cause: {Cause}",
                        registryName, retry.Package, retry.BundleKey, ex.Message);
                    return Observable.Return(0);
                });
        });

    /// <summary>
    /// Records the attempt — which suppresses the same bundle for <see cref="ReattemptAfter"/> —
    /// only when the bundle was INSPECTED: its bytes arrived and the install's gates judged them
    /// (adopted, declined, unreadable). A transfer that did not complete (the adoption's own
    /// <see cref="BundleAdoptionKind.FetchFailed"/> outcome, which <see cref="PluginBundleClient.Adopt"/>
    /// reports as a zero count; a timeout; a transport fault; a transient registry status) is not
    /// recorded, so the next ordinary pass asks again once the registry recovers.
    /// </summary>
    private void Settle(
        string key, Retry retry, BundleAdoptionLedger? ledger, string registryUrl, BundleAdoptionOutcome? before,
        Exception? fault, string registryName, ILogger? logger, string? bytesTag)
    {
        var after = LastOutcome(ledger, registryUrl, retry.Package);
        // FetchFailed: the transfer did not complete. NotServed: the index advertised the bundle but
        // the registry answered 404 for its bytes — the index can name a bundle before its bytes are
        // reachable, and the same reference is served moments later. Neither judged any bytes.
        var fetchFailed = after is not null && !ReferenceEquals(after, before)
                                            && after.Kind is BundleAdoptionKind.FetchFailed or BundleAdoptionKind.NotServed;
        if (fetchFailed || IsTransferFault(fault))
        {
            attempts.TryRemove(key, out _);
            logger?.LogInformation(
                "[RegistryUpdate] {Name}: {Package}: bundle {Bundle} did not arrive ({Cause}) — not recorded "
                + "as tried; the next pass asks again.",
                registryName, retry.Package, retry.BundleKey,
                fetchFailed ? after!.Reason ?? "fetch failed" : fault!.GetType().Name);
            return;
        }
        attempts[key] = new Attempt(retry.BundleKey, DateTimeOffset.UtcNow) { BytesTag = bytesTag };
    }

    /// <summary>The tag of the bytes the adoption just judged, when they came over the HTTP route
    /// (no OCI artifact) and the registry stated one; null otherwise.</summary>
    private static string? BytesTagOf(PluginBundleClient bundles, Retry retry)
        => retry.Bundle is { } bundle && bundle.Artifact is not { Length: > 0 }
            ? bundles.HeldBytesTag(bundle.Plugin, bundle.Version)
            : null;

    /// <summary>A fault of the TRANSFER rather than of the bytes — the bundle was never judged.</summary>
    internal static bool IsTransferFault(Exception? fault) => fault switch
    {
        null => false,
        // Unreadable bytes WERE judged: a corrupt archive is an inspected bundle, whatever its base type.
        InvalidDataException => false,
        // IOException covers a store write that failed before the landing completed (the bytes
        // were never published here) as well as a transport read.
        TimeoutException or HttpRequestException or OperationCanceledException or IOException => true,
        RegistryResponseException registry => registry.IsTransientFailure,
        _ => fault.InnerException is { } inner && IsTransferFault(inner),
    };

    private static BundleAdoptionOutcome? LastOutcome(BundleAdoptionLedger? ledger, string registryUrl, string package)
        => ledger?.Outcomes.LastOrDefault(o =>
            string.Equals(o.PluginId, package, StringComparison.OrdinalIgnoreCase)
            && string.Equals(o.Registry.TrimEnd('/'), registryUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));

    private static string Key(string registryUrl, string package) => $"{registryUrl.TrimEnd('/')}|{package}";
}
