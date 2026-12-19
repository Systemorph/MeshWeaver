using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reactive.Linq;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Hosting;

/// <summary>
/// How a source directory's <c>_current</c> pointer resolved (MeshWeaver#3461) — the answer every
/// reader takes, plus the reason it fell back, which retention needs and readers discard.
/// </summary>
/// <param name="Directory">The directory that holds the publication which applies: the generation
/// the pointer names, or the source directory itself. Never null, never outside the source
/// directory — this is the value <see cref="ShippedPrebuiltBundles.PublicationDirectoryOf"/> returns.</param>
/// <param name="Named">The name the pointer carried, or null when there is no pointer or it was
/// blank. Set even when the name was REFUSED, so a diagnostic can quote what a publisher wrote.</param>
/// <param name="Fault">Why the pointer did not resolve to a generation on disk, or null. Null with
/// a null <paramref name="Named"/> is the flat layout — the normal state today, not a fault.</param>
public readonly record struct PublicationPointer(string Directory, string? Named, string? Fault)
{
    /// <summary>True when the pointer resolved to a generation subdirectory of the source.</summary>
    public bool IsGeneration => Fault is null && Named is not null;
}

/// <summary>
/// Adopts the prebuilt-assembly bundles the IMAGE ITSELF ships (issue #1660 WS1): at boot, before
/// the dynamic-NodeType sweep decides what to build, every <c>*.zip</c> under the image's
/// <c>prebuilt/</c> directory is read with <c>BundleReader</c> and seeded through
/// <see cref="PrebuiltAssemblySeeder"/> — so a NodeType whose bytes were compiled in CI against
/// THIS image's framework is <c>AlreadyBaked</c> to the sweep's store probe instead of a Roslyn
/// compile on the pod's critical path.
///
/// <para><b>The MVID gate holds here exactly as everywhere else.</b> Each bundle's manifest names
/// the framework MVID it was compiled against; <c>PrebuiltAssemblySeeder.DeclineReason</c> declines
/// anything that is not an exact match with the running process, and a declined bundle costs what
/// today costs — a compile. That makes shipping a bundle strictly safe: it can only ever REMOVE
/// compiles, never load ABI-incompatible bytes. (It also means the bundle must be produced from the
/// same compilation that produced the image's own Graph.dll — a bundle baked by a DIFFERENT build,
/// e.g. another CI run of the same tree with a different version stamp, declines wholesale until
/// framework-identity determinism lands: #1660 WS3.)</para>
///
/// <para><b>Best-effort by design, loudly.</b> A missing directory is the normal state of every
/// deployment that ships no bundles. A corrupt bundle, a bundle for content this mesh does not
/// hold, or a seed that cannot complete is LOGGED and skipped — the sweep then compiles that type
/// as it would have anyway. This is a fallback to today's behaviour, not a swallowed verdict:
/// nothing downstream certifies anything based on what happened here (the bake gate probes the
/// STORE, which only ever holds what was actually adopted).</para>
/// </summary>
public static class ShippedPrebuiltBundles
{
    /// <summary>Config key overriding where the shipped bundles live.
    /// Default: <see cref="DefaultDirectory"/>.</summary>
    public const string DirectoryConfigKey = "PreWarm:PrebuiltDirectory";

    /// <summary>
    /// Config key naming the CI-PUBLISHED bundle root (issue #1660 WS3) — a mounted storage
    /// directory (on AKS, a path under the shared <c>/data</c> Azure Files share) that CI fills
    /// with framework-identity-keyed bundle directories:
    /// <c>&lt;root&gt;/&lt;frameworkIdentity&gt;/&lt;source&gt;/&lt;bundle&gt;.zip</c>
    /// (written by <c>.github/scripts/publish-bake-bundles.sh</c> from the
    /// <c>mw-plugin-test --bake-output</c> artifact). At boot the pod seeds ONLY its own
    /// identity's subdirectory — CI builds are commit-deterministic, so the bake published for
    /// commit X is found by exactly the images built from commit X. Unset (the default) the lane
    /// is inert. Distinct from <see cref="DirectoryConfigKey"/>, which names bundles the IMAGE
    /// itself ships.
    /// </summary>
    public const string PublishedRootConfigKey = "PreWarm:PrebuiltBundleRoot";

    /// <summary>
    /// 🚨 The completeness sentinel of a published source directory (must match the
    /// <c>SENTINEL</c> in <c>.github/scripts/publish-bake-bundles.sh</c>): the publisher writes it
    /// strictly LAST, after every bundle uploaded, so its presence is the atomic "this publication
    /// is whole" fact. The reader honours the same contract — a source directory without it (a
    /// publish that died mid-way) is never seeded: adopting a PARTIAL bake would stamp types as
    /// built from a set that is missing members, and the pre-warmer would trust it. Its content
    /// lists the bundle file names, so a listed-but-missing bundle also reads as torn.
    /// </summary>
    public const string CompletionSentinelFileName = "_complete";

    /// <summary>
    /// 🚨 THE seal read, in ONE place (#3876): the sentinel's lines, or <c>null</c> when the
    /// sentinel is not there AT THE OPEN. Every reader of
    /// <see cref="CompletionSentinelFileName"/> goes through here —
    /// <see cref="CompletePublishedBundlesOf"/> in this file, and the three catalogue readings
    /// (<c>PublishedBundleCatalogue.SealedPublicationOf</c>, <c>CompletePublicationOf</c> and
    /// <c>DeclaredBundlesOf</c>, which delegate to this method).
    ///
    /// <para><b>Why the existence check cannot lead.</b> The publisher UNSEALS before it
    /// republishes and re-seals LAST (<c>publish-bake-bundles.sh</c>), and retention deletes a
    /// sentinel before removing an identity — so a seal observed by <c>File.Exists</c> can be gone
    /// by the time the read opens it. <c>File.Exists</c> followed by <c>File.ReadAllLines</c>
    /// therefore throws <see cref="FileNotFoundException"/> (or
    /// <see cref="DirectoryNotFoundException"/>, which is what a removed parent throws) for a
    /// condition every one of these readers already has a correct answer for. Only the OPEN can
    /// decide whether a seal is readable.</para>
    ///
    /// <para>🚨 <b>Only ABSENCE is classified.</b> A seal that is present but unreadable — locked,
    /// denied, a short read — is NOT an absent seal, and must keep surfacing: answering "torn" for
    /// it would let a permanent fault wear the self-healing "come back in a moment" costume.</para>
    /// </summary>
    /// <param name="sentinel">The full path of the sentinel file.</param>
    /// <param name="readLines">The read to perform. Tests inject one that removes the seal AT the
    /// open, which is the only way to exercise the race deterministically.</param>
    public static string[]? ReadSealLines(string sentinel, Func<string, string[]>? readLines = null)
    {
        try
        {
            return (readLines ?? File.ReadAllLines)(sentinel);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// 🚨 The publication POINTER of a source directory (must match the <c>POINTER</c> in
    /// <c>.github/scripts/publish-bake-bundles.sh</c>): one line naming the SUBDIRECTORY that
    /// holds the publication which currently applies.
    ///
    /// <para><b>Why a pointer at all (#3461).</b> In the flat layout a publisher replaces a
    /// publication IN PLACE — it deletes <see cref="CompletionSentinelFileName"/>, uploads over
    /// the live files, and re-seals. Two publishers interleaved on one prefix therefore both
    /// unseal, both upload, and the last to seal writes a sentinel over a directory holding SOME
    /// OF EACH one's bytes: one seal, one generation, self-consistent to every consumer and wrong.
    /// The byte-level postcondition in the publisher REFUSES to seal that, which turns a silent
    /// mix into a loud refusal — but it is a postcondition, not mutual exclusion, and it leaves
    /// the interval between its last verification read and the seal.</para>
    ///
    /// <para><b>What the pointer changes.</b> Each publication is written into its OWN directory,
    /// named by the publisher's run-unique publication token, so two publishers never write the
    /// same bytes and a mix becomes UNREPRESENTABLE rather than merely detectable. Publishing then
    /// ends with one small write that moves this pointer, and a reader sees either the previous
    /// generation — intact, sealed, still on the shelf — or the new one.</para>
    ///
    /// <para>🚨 <b>Absent means the FLAT layout, and that is the fail-safe direction.</b> A source
    /// directory with no pointer IS its own publication directory, which is exactly today's
    /// behaviour and stays legal for as long as any pinned reader needs it. The migration order,
    /// the retention rule, and what each phase does and does not close are in
    /// <c>Doc/Architecture/SealedPublicationGenerations</c>.</para>
    /// </summary>
    public const string PublicationPointerFileName = "_current";

    /// <summary>
    /// The directory that actually holds <paramref name="sourceDirectory"/>'s publication: the
    /// generation its <see cref="PublicationPointerFileName"/> names, or the source directory
    /// itself when there is no usable pointer.
    ///
    /// <para>🚨 <b>Every read of a published source directory goes through this, and every path
    /// composed under it is composed under the RESULT.</b> A caller that resolves the pointer and
    /// then composes against the source directory reads the flat layout's bytes while believing it
    /// read the pointed-to generation — silently, because during the migration both paths exist.
    /// That is why <c>PublishedBundleCatalogue.SealedPublicationOf</c> and
    /// <c>PublishedBundleCatalogue.SealedModulesOf</c> HAND BACK the directory they read rather
    /// than leaving each caller to resolve it a second time.</para>
    ///
    /// <para>🚨 <b>It never fails; it falls back.</b> A pointer that is absent, empty, unreadable,
    /// not a single path segment, or that names a directory which is not there resolves to the
    /// source directory. While the flat copy still exists that is the previous behaviour exactly;
    /// once it does not, the source directory carries no sentinel and the existing readers already
    /// answer "being republished right now" and back off — the same self-healing shape, never a
    /// mix. A pointer is a NAME, so anything carrying a directory separator, a root, or a
    /// <c>.</c>/<c>..</c> segment is refused outright: a publication pointer must never be able to
    /// address bytes outside its own source directory.</para>
    /// </summary>
    /// <param name="sourceDirectory">A <c>&lt;root&gt;/&lt;identity&gt;/&lt;source&gt;</c> directory.</param>
    /// <param name="logger">Diagnostics. A REFUSED pointer is a warning — it means a publisher
    /// wrote something this reader will not follow, which is worth seeing.</param>
    public static string PublicationDirectoryOf(string sourceDirectory, ILogger? logger = null)
        => ResolvePublicationPointer(sourceDirectory, logger).Directory;

    /// <summary>
    /// The SAME resolution <see cref="PublicationDirectoryOf"/> performs, with the reason it fell
    /// back kept instead of discarded.
    ///
    /// <para>🚨 <b>It exists so retention and the readers can never disagree about which
    /// generation applies.</b> A sweep that decides a generation is unreferenced is deciding it is
    /// unreachable, and "unreachable" is defined by exactly these rules — so re-deriving them
    /// beside the sweep would be two implementations of one contract, drifting silently, with the
    /// failure landing as a DELETED publication that readers were still resolving. Every reader
    /// calls <see cref="PublicationDirectoryOf"/>, which is this method with
    /// <see cref="PublicationPointer.Directory"/> taken and the rest dropped.</para>
    ///
    /// <para>🚨 A non-null <see cref="PublicationPointer.Fault"/> means <b>a publisher wrote a
    /// pointer this reader will not follow</b> — which is NOT the same as "there is no pointer".
    /// Retention treats it as an unreadable publication inventory and protects every generation of
    /// the source: an inventory that could not be read licenses no deletion.</para>
    /// </summary>
    /// <param name="sourceDirectory">A <c>&lt;root&gt;/&lt;identity&gt;/&lt;source&gt;</c> directory.</param>
    /// <param name="logger">Diagnostics — the same lines <see cref="PublicationDirectoryOf"/> has always logged.</param>
    public static PublicationPointer ResolvePublicationPointer(string sourceDirectory, ILogger? logger = null) =>
        ResolvePublicationPointer(sourceDirectory, CancellationToken.None, logger);

    /// <summary>Resolves a publication pointer under its filesystem worker's cancellation.</summary>
    /// <param name="sourceDirectory">The source publication directory.</param>
    /// <param name="cancellationToken">Cancellation of the worker that owns the read.</param>
    /// <param name="logger">Diagnostics for a refused pointer.</param>
    public static PublicationPointer ResolvePublicationPointer(
        string sourceDirectory, CancellationToken cancellationToken, ILogger? logger = null)
        => ResolvePublicationPointer(sourceDirectory, cancellationToken, logger, BundleShareIo.Real);

    /// <summary>Resolves a publication pointer through the share-walk IO seam.</summary>
    /// <param name="sourceDirectory">The source publication directory.</param>
    /// <param name="cancellationToken">Cancellation of the worker that owns the read.</param>
    /// <param name="logger">Diagnostics for a refused pointer.</param>
    /// <param name="io">The file operations to perform (<see cref="BundleShareIo.Real"/> in production).</param>
    internal static PublicationPointer ResolvePublicationPointer(
        string sourceDirectory, CancellationToken cancellationToken, ILogger? logger, BundleShareIo io)
        => ResolvePublicationPointer(sourceDirectory, cancellationToken, logger, io, LogLevel.Warning);

    /// <summary>
    /// <see cref="ResolvePublicationPointer(string, CancellationToken, ILogger?, BundleShareIo)"/> with
    /// the level a REFUSED pointer (not a single directory name, or naming a generation that is not on
    /// disk) is logged at. Readers keep Warning. A collection pass passes Information and counts the
    /// refusals from <see cref="PublicationPointer.Fault"/> on its one outcome line instead — one
    /// Warning per bad source would break that pass's one-line contract (#7349).
    /// </summary>
    /// <param name="sourceDirectory">The source publication directory.</param>
    /// <param name="cancellationToken">Cancellation of the worker that owns the read.</param>
    /// <param name="logger">Diagnostics for a refused pointer.</param>
    /// <param name="io">The file operations to perform.</param>
    /// <param name="refusedPointerLevel">The level of the refused-pointer diagnostics.</param>
    internal static PublicationPointer ResolvePublicationPointer(
        string sourceDirectory, CancellationToken cancellationToken, ILogger? logger, BundleShareIo io,
        LogLevel refusedPointerLevel)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var pointer = Path.Combine(sourceDirectory, PublicationPointerFileName);
        string? named;
        try
        {
            var exists = io.FileExists(pointer);
            cancellationToken.ThrowIfCancellationRequested();
            if (!exists)
                return new PublicationPointer(sourceDirectory, null, null);
            named = io.ReadAllLines(pointer)
                .Select(l => l.Trim())
                .FirstOrDefault(l => l.Length > 0);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A pointer being replaced right now reads short, or not at all. That is the ONE
            // window this layout has, it is a single small write rather than a whole publication,
            // and it degrades to the generation that applied a moment ago — never to a mix.
            logger?.LogInformation(ex,
                "ShippedPrebuiltBundles: {Pointer} could not be read — reading {SourceDirectory} "
                + "as its own publication directory; a pointer being replaced reads this way, and "
                + "the next read resolves it", pointer, sourceDirectory);
            cancellationToken.ThrowIfCancellationRequested();
            return new PublicationPointer(sourceDirectory, null,
                $"the pointer could not be read ({ex.GetType().Name}: {ex.Message})");
        }

        if (string.IsNullOrEmpty(named))
            // An EMPTY pointer is the mid-write reading of a pointer being replaced, so it is a
            // fault for retention's purposes too: which generation applies is unknown right now.
            return new PublicationPointer(sourceDirectory, null, "the pointer is empty");

        if (named is "." or ".."
            || named != Path.GetFileName(named)
            || Path.IsPathRooted(named)
            || named.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) >= 0)
        {
            logger?.Log(refusedPointerLevel,
                "ShippedPrebuiltBundles: {Pointer} names '{Named}', which is not a single "
                + "directory name — a publication pointer may only address a subdirectory of its "
                + "own source directory. Reading {SourceDirectory} as its own publication "
                + "directory instead", pointer, named, sourceDirectory);
            cancellationToken.ThrowIfCancellationRequested();
            return new PublicationPointer(sourceDirectory, named,
                $"the pointer names '{named}', which is not a single directory name");
        }

        var generation = Path.Combine(sourceDirectory, named);
        cancellationToken.ThrowIfCancellationRequested();
        var generationExists = io.DirectoryExists(generation);
        cancellationToken.ThrowIfCancellationRequested();
        if (!generationExists)
        {
            logger?.Log(refusedPointerLevel,
                "ShippedPrebuiltBundles: {Pointer} names generation '{Named}', which is not on "
                + "disk — reading {SourceDirectory} as its own publication directory instead. A "
                + "generation the pointer names must outlive the pointer",
                pointer, named, sourceDirectory);
            cancellationToken.ThrowIfCancellationRequested();
            return new PublicationPointer(sourceDirectory, named,
                $"the pointer names generation '{named}', which is not on disk");
        }
        return new PublicationPointer(generation, named, null);
    }

    /// <summary>The conventional location — <c>prebuilt/</c> beside the app binaries, which is
    /// where the publish lays <c>$(PrebuiltBakeDir)</c> bundles into the image.</summary>
    public static string DefaultDirectory => Path.Combine(AppContext.BaseDirectory, "prebuilt");

    /// <summary>Budget for the one NodeType enumeration query (mirrors the sweep's own).</summary>
    private static readonly TimeSpan EnumerationBudget = TimeSpan.FromSeconds(30);

    /// <summary>Per-assembly seed budget. The node demonstrably exists (it came out of the
    /// enumeration), so the seed's stream read is a replay plus one owned write — a seed that
    /// cannot settle inside this is a wedged owner hub, and holding the whole boot on it would
    /// turn an optimisation into an outage. On elapse the type simply compiles in the sweep.</summary>
    private static readonly TimeSpan SeedBudget = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Seeds every shipped bundle and emits the number of assemblies ADOPTED (0 when the directory
    /// is absent or empty — the normal state of a deployment without bundles). Cold; never faults:
    /// every per-bundle and per-seed failure folds into "not adopted" with a warning, because the
    /// sweep behind this compiles whatever was not adopted.
    /// </summary>
    /// <param name="mesh">The mesh hub (supplies the workspace, the I/O pool and the services).</param>
    /// <param name="directory">Bundle directory override; null uses <see cref="DefaultDirectory"/>.</param>
    /// <param name="logger">Diagnostics.</param>
    public static IObservable<int> SeedAll(IMessageHub mesh, string? directory, ILogger? logger)
        => Observable.Defer(() =>
        {
            var dir = string.IsNullOrWhiteSpace(directory) ? DefaultDirectory : directory;
            return SeedBundles(mesh, dir, ct => ImageBundlesOf(dir, ct), logger)
                .Select(tally => tally.Covered);
        });

    /// <summary>
    /// The <c>*.zip</c> bundles directly under an image bundle directory, in ordinal order. Runs on
    /// the seeding pool's blocking leg, and checks <paramref name="cancellationToken"/> between
    /// entries: the leg is joined by <c>IoPool.Drain</c>, so a walk that ignores the pool's token
    /// holds the silo's teardown join (MeshWeaver#2480).
    /// </summary>
    /// <param name="directory">The directory to list.</param>
    /// <param name="cancellationToken">The pool leaf's token; cancelled when the pool drains.</param>
    internal static List<string> ImageBundlesOf(string directory, CancellationToken cancellationToken)
        => OrdinalListing(
            Directory.EnumerateFiles(directory, "*.zip", SearchOption.TopDirectoryOnly), cancellationToken);

    /// <summary>
    /// Materializes a directory enumeration with a token check per ENTRY, then sorts it ordinally.
    /// Never <c>Enumerate….OrderBy(…)</c>: a sort must drain the whole enumeration before its first
    /// element reaches a check, so on a large or slow share the listing itself was invisible to the
    /// drain (review on #5452).
    /// </summary>
    internal static List<string> OrdinalListing(IEnumerable<string> entries, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var listed = new List<string>();
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            listed.Add(entry);
        }
        listed.Sort(StringComparer.Ordinal);
        return listed;
    }

    /// <summary>
    /// Seeds the CI-published bundles for THIS process's framework identity from the configured
    /// published root (<see cref="PublishedRootConfigKey"/>): the pod resolves its own
    /// <c>FrameworkVersion</c> and seeds
    /// <c>&lt;root&gt;/&lt;identity&gt;/&lt;source&gt;/*.zip</c> — the layout CI's publish step
    /// writes, one <c>&lt;source&gt;</c> subdirectory per producing repo — honouring the
    /// completeness contract: only source directories sealed by
    /// <see cref="CompletionSentinelFileName"/> are read, and only the bundles the sentinel
    /// LISTS. Emits the number of assemblies adopted; inert (0, debug-logged) when the root is
    /// not configured, and loud-but-degrading like <see cref="SeedAll"/> everywhere else — a
    /// missing, torn, or partial publication only ever costs what today costs, a compile.
    /// </summary>
    /// <param name="mesh">The mesh hub (supplies the workspace, the I/O pool and the services).</param>
    /// <param name="publishedRoot">The published bundle root, or null/blank when the deployment
    /// does not consume CI bakes.</param>
    /// <param name="logger">Diagnostics.</param>
    public static IObservable<int> SeedPublishedRoot(IMessageHub mesh, string? publishedRoot, ILogger? logger)
        => Observable.Defer(() =>
        {
            if (string.IsNullOrWhiteSpace(publishedRoot))
            {
                logger?.LogDebug(
                    "ShippedPrebuiltBundles: no published bundle root configured ({Key}) — "
                    + "CI-published bakes are not consumed here", PublishedRootConfigKey);
                // 🚨 RECORD the absence, do not merely return it (#4063). "This deployment
                // consumes no CI bakes" and "nobody measured" are different facts, and a census
                // that cannot tell them apart is the instrument this issue was filed for lacking.
                mesh.ServiceProvider.GetService<SealedSyncCensus>()?.RecordPublication(
                    new SealedPublicationReading(
                        PrebuiltAssemblySeeder.LiveFrameworkMvid, null, [], DateTimeOffset.UtcNow));
                return Observable.Return(0);
            }
            var identity = PrebuiltAssemblySeeder.LiveFrameworkMvid;
            var dir = Path.Combine(publishedRoot, identity);
            if (!Directory.Exists(dir))
                // Info, not debug: on a deployment that HAS opted in, "CI published nothing for
                // this identity" is the one line that explains why the sweep is compiling.
                logger?.LogInformation(
                    "ShippedPrebuiltBundles: no CI-published bundles for framework identity "
                    + "{Identity} under {Root} — the sweep compiles instead",
                    identity, publishedRoot);

            // 🚨 Modules:VersionStrictness (2026-09-08). Under Exact only this identity's directory
            // is read — byte for byte what shipped before. Under Family / Minimum a source that
            // this identity has NOT sealed is taken from the newest sealed publication of another
            // identity the policy admits (same platform line / any line), and every assembly of
            // such a bundle proves its platform links before it lands. See PrebuiltAdoptionPolicy.
            var declined = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            var context = AdoptionContext.For(mesh, publishedRoot, logger) with
            {
                OnDeclined = path => declined.TryAdd(path, 0),
            };
            // 🚨 ONE resolution, two readers (#3461). The markers the sync reconciler decides on
            // and the bundles this pass adopts must come from the SAME publication: resolving the
            // pointer here and again inside the walk would straddle a pointer move and hand the
            // reconciler one generation's commit while the bytes came from another.
            var resolved = SealedPublicationIndex.ReadResolvedFor(publishedRoot, identity, logger);
            var exactSealed = resolved.Select(r => r.Source).ToList();
            var publicationDirectories = resolved.ToDictionary(
                r => r.Source.Source, r => r.Directory, StringComparer.OrdinalIgnoreCase);
            // 🚨 The census DENOMINATOR (#4063). This is the same reading SealedSyncGate decides
            // on, taken at the same moment the bundles are adopted — so /health states what this
            // identity holds, not what a later, differently-timed read would say. It is the SAME
            // snapshot the walk below composes under, so the number on /health and the bytes on
            // disk can never describe two different publications either.
            mesh.ServiceProvider.GetService<SealedSyncCensus>()?.RecordPublication(
                new SealedPublicationReading(
                    identity, publishedRoot, [.. exactSealed], DateTimeOffset.UtcNow));
            return SeedBundles(mesh, dir,
                    ct => CompletePublishedBundlesOf(dir, logger, ct, publicationDirectories: publicationDirectories)
                        .Concat(FallbackPublishedBundlesOf(publishedRoot, identity, exactSealed, context, logger, ct))
                        .ToList(),
                    logger, context: context)
                // 🚨 The publication and the SOURCES are one unit: hand what was sealed and what
                // was declined to the sync layer (when one is registered), which brings the
                // sources onto the sealed commit. See IPublicationSyncReconciler.
                .SelectMany(tally =>
                {
                    // 🚨 A pass the pool ended for teardown (#2480) reconciles NOTHING: its declined
                    // set is whatever the walk reached before the cancel, and dispatching imports from
                    // a process that is draining is starting work nobody will join (review on #5452).
                    if (tally.Leaving > 0)
                        return Observable.Return(tally.Covered);
                    var reconciler = mesh.ServiceProvider.GetService<IPublicationSyncReconciler>();
                    if (reconciler is null)
                        return Observable.Return(tally.Covered);
                    return reconciler
                        .Reconcile(identity, exactSealed, declined.Keys.ToImmutableArray())
                        .Do(dispatched =>
                        {
                            if (dispatched > 0 || !declined.IsEmpty)
                                logger?.LogInformation(
                                    "ShippedPrebuiltBundles: {Declined} type(s) declined on their source "
                                    + "fingerprint; the sync reconciler dispatched {Dispatched} import(s) "
                                    + "to bring the sources onto the sealed commit",
                                    declined.Count, dispatched);
                        })
                        .Select(_ => tally.Covered);
                });
        });

    /// <summary>
    /// The bundles of OTHER identities the policy admits, for every source this identity has not
    /// sealed itself: newest platform version first (the <c>_releases</c> markers name each
    /// identity's version), sealed sources only, one publication per source name. Under
    /// <see cref="VersionStrictness.Exact"/> this is empty. Runs on the seeding pool's blocking leg,
    /// and checks <paramref name="cancellationToken"/> before each identity and each source — it is
    /// the longest walk of the share this pass takes (MeshWeaver#2480).
    /// </summary>
    private static IEnumerable<string> FallbackPublishedBundlesOf(
        string publishedRoot, string liveIdentity, IReadOnlyList<SealedSource> exactSealed,
        AdoptionContext context, ILogger? logger, CancellationToken cancellationToken)
    {
        if (context.Strictness == VersionStrictness.Exact)
            return [];
        var sealedHere = exactSealed.Where(s => s.IsSealed).Select(s => s.Source)
            .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = context.VersionByIdentity
            .Where(kv => !string.Equals(kv.Key, liveIdentity, StringComparison.Ordinal))
            .Where(kv => PrebuiltAdoptionPolicy
                .Decide(context.Strictness, new PrebuiltAdoptionPolicy.Candidate(kv.Key, kv.Value, null), context.Live)
                .Adopts)
            // 🚨 Newest by SEALED-PUBLICATION LINEAGE, never by the version LABEL the marker is named
            // with (#3542) — the shared total order, so this sweep and the self-updater can never
            // disagree about which publication is the newest one.
            .OrderByDescending(kv => kv.Value, Plugin.Packaging.PlatformReleaseOrder.Newest)
            .Select(kv => (Identity: kv.Key, Version: kv.Value))
            .ToList();
        return WalkFallbackIdentities(
            publishedRoot, candidates, sealedHere, context.Strictness.ToString(),
            PrebuiltAdoptionPolicy.RunningPlatformVersion, logger, cancellationToken, BundleShareIo.Real).Bundles;
    }

    /// <summary>What one cross-identity walk read, and what it took.</summary>
    /// <param name="Bundles">The bundles taken, in walk order.</param>
    /// <param name="IdentitiesListed">Identity directories listed (one listing each).</param>
    /// <param name="SourcesRead">Source publications READ — only the ones the walk still needed.</param>
    /// <param name="SourcesTaken">Sources whose publication was taken from another identity.</param>
    internal sealed record FallbackWalk(ImmutableList<string> Bundles, int IdentitiesListed, int SourcesRead, int SourcesTaken);

    /// <summary>
    /// 🚨 THE CROSS-IDENTITY WALK, costed by what it still NEEDS (<c>Doc/Architecture/CiContentBake</c>
    /// → "The published-root walk"). For each admitted identity, newest first: ONE listing of its
    /// source directories, then a read of only the sources no newer identity (and not this one's
    /// own) has already supplied. A source already taken costs nothing.
    ///
    /// <para><b>Why (the incident).</b> The walk used to read EVERY source of EVERY admitted
    /// identity in full — pointer, seal, an existence probe per listed bundle, two markers, the seal
    /// again, the probes again, and every bundle's MANIFEST (a zip open) — and only then ask whether
    /// it needed any of them. Under <c>Family</c> strictness every identity on the platform line is
    /// admitted, so the cost grew with the share's whole history while the answer stayed "nothing
    /// more to take". Measured on memex pod <c>…-5d998</c> (roll to 3.0.0-ci.10310, 2026-10-09):
    /// the walk took its one source from the newest identity at 11:45:45 and then read the rest of
    /// the share, silently, until 11:53:29; all 71 bundles were then judged in 38 s. 8 min 24 s
    /// before readiness, nothing adopted.</para>
    ///
    /// <para>Selection is unchanged: newest identity first, sealed sources only (the ladder
    /// included), one publication per source name, the first sealed one wins. Identities absent on
    /// disk are answered by ONE listing of the root rather than one probe each.</para>
    /// </summary>
    /// <param name="publishedRoot">The published bundle root.</param>
    /// <param name="candidates">The admitted identities, newest first, with their platform versions.</param>
    /// <param name="sealedHere">Sources the live identity seals itself — never taken from another.</param>
    /// <param name="strictness">The strictness name, for the log line.</param>
    /// <param name="runningPlatformVersion">The running platform build, for the ladder.</param>
    /// <param name="logger">Diagnostics.</param>
    /// <param name="cancellationToken">The pool leaf's token, checked before each identity and source.</param>
    /// <param name="io">The file operations to perform.</param>
    internal static FallbackWalk WalkFallbackIdentities(
        string publishedRoot, IReadOnlyList<(string Identity, string Version)> candidates,
        IReadOnlySet<string> sealedHere, string strictness, string? runningPlatformVersion,
        ILogger? logger, CancellationToken cancellationToken, BundleShareIo io)
    {
        var bundles = new List<string>();
        if (candidates.Count == 0)
            return new FallbackWalk(bundles.ToImmutableList(), 0, 0, 0);
        var started = DateTimeOffset.UtcNow;
        cancellationToken.ThrowIfCancellationRequested();
        ImmutableHashSet<string> onDisk;
        try
        {
            // ONE listing of the root answers "which candidate identities are still on the share" —
            // retention prunes identity directories while their release markers stay, so most
            // candidates are typically absent, and a probe each was a round-trip each.
            onDisk = io.EnumerateDirectories(publishedRoot)
                .Select(d => Path.GetFileName(d)!)
                .ToImmutableHashSet(StringComparer.Ordinal);
        }
        catch (DirectoryNotFoundException)
        {
            return new FallbackWalk(bundles.ToImmutableList(), 0, 0, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The fallback is an addition to this identity's own bundles, which are already
            // listed: an unreadable root costs the cross-identity half, loudly, never the pass.
            logger?.LogWarning(ex,
                "ShippedPrebuiltBundles: could not list {Root} — no publication is taken from another "
                + "identity on this pass; the sweep compiles whatever stays uncovered", publishedRoot);
            return new FallbackWalk(bundles.ToImmutableList(), 0, 0, 0);
        }
        var taken = new HashSet<string>(sealedHere, StringComparer.OrdinalIgnoreCase);
        int listedIdentities = 0, sourcesRead = 0, sourcesTaken = 0;
        foreach (var (identity, version) in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!onDisk.Contains(identity))
                continue;
            var identityDir = Path.Combine(publishedRoot, identity);
            IReadOnlyList<string> sources;
            try
            {
                sources = OrdinalListing(io.EnumerateDirectories(identityDir), cancellationToken);
            }
            catch (DirectoryNotFoundException)
            {
                // Removed between the root listing and this one (retention): nothing here to take.
                continue;
            }
            listedIdentities++;
            foreach (var sourceDir in sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var source = Path.GetFileName(sourceDir)!;
                // 🚨 THE WHOLE FIX: a source a newer identity (or this instance itself) already
                // supplied is never read again. The selection rule is "first sealed publication
                // wins", so reading it could not change the answer — only the cost.
                if (taken.Contains(source))
                    continue;
                sourcesRead++;
                // One pointer resolution, used for the bytes AND the reading (#3461).
                var pointer = ResolvePublicationPointer(sourceDir, cancellationToken, logger, io);
                // The cheap half first: an unsealed or torn publication is answered by its seal
                // alone, before any marker or manifest is opened.
                if (SealedBundlesOfPublication(pointer.Directory, logger, cancellationToken, null, io) is not { } listed)
                    continue;
                var reading = SealedPublicationIndex.ReadSourceFor(
                    sourceDir, pointer, runningPlatformVersion, logger, io);
                if (!reading.IsSealed || !taken.Add(source))
                    continue;
                if (listed.Count == 0)
                    continue;
                sourcesTaken++;
                logger?.LogInformation(
                    "ShippedPrebuiltBundles: '{Source}' is not sealed for this identity; taking its "
                    + "publication sealed for platform {Version} (identity {Identity}) under "
                    + "{Strictness} strictness — each assembly proves its platform links before it lands",
                    source, version, identity, strictness);
                bundles.AddRange(listed);
            }
        }
        logger?.LogInformation(
            "ShippedPrebuiltBundles: cross-identity walk over {Root}: {Candidates} admitted identity(ies), "
            + "{Listed} on the share and listed, {SourcesRead} source publication(s) read (only those no "
            + "newer identity had supplied), {Taken} taken — in {Elapsed}",
            publishedRoot, candidates.Count, listedIdentities, sourcesRead, sourcesTaken,
            DateTimeOffset.UtcNow - started);
        return new FallbackWalk(bundles.ToImmutableList(), listedIdentities, sourcesRead, sourcesTaken);
    }

    /// <summary>
    /// Everything a tolerant adoption needs, resolved ONCE per sweep: the strictness, the live
    /// side, the identity→version map, the running platform's type surface (built lazily — a
    /// sweep that adopts only this identity's bundles never reads a single platform assembly),
    /// and the witness a stale-source decline is reported through.
    /// </summary>
    private sealed record AdoptionContext(
        VersionStrictness Strictness,
        PrebuiltAdoptionPolicy.Live Live,
        IReadOnlyDictionary<string, string> VersionByIdentity,
        Lazy<ModulePlatformSurface> Surface,
        Func<string, string?>? LiveDependencyIdOf,
        string? LiveToolchainId)
    {
        /// <summary>Receives the path of every NodeType whose entry was declined on its source
        /// fingerprint (#2813) — the reconciler's input.</summary>
        public Action<string>? OnDeclined { get; init; }

        public static AdoptionContext For(IMessageHub mesh, string? publishedRoot, ILogger? logger)
            => new(
                PrebuiltAdoptionPolicy.Resolve(mesh.ServiceProvider),
                PrebuiltAdoptionPolicy.LiveOf(mesh.ServiceProvider),
                SealedPublicationIndex.ReleasesOf(publishedRoot, logger),
                new Lazy<ModulePlatformSurface>(
                    () => ModulePlatformSurface.OfRunningProcess(AppContext.BaseDirectory),
                    LazyThreadSafetyMode.ExecutionAndPublication),
                NodeTypeCompilationHelpers.DependencyIdResolverOf(mesh),
                NodeTypeCompilationHelpers.ProcessToolchainId);

        /// <summary>The identity/version/floor decision for one bundle manifest.</summary>
        public AdoptionDecision Decide(Plugin.Packaging.BundleReader.Manifest manifest)
            => PrebuiltAdoptionPolicy.Decide(
                Strictness,
                new PrebuiltAdoptionPolicy.Candidate(
                    manifest.FrameworkMvid,
                    manifest.FrameworkMvid is { Length: > 0 } id && VersionByIdentity.TryGetValue(id, out var v) ? v : null,
                    manifest.Module?.MinMeshVersion)
                {
                    ProducerPlatformVersion = manifest.ProducerPlatformVersion,
                    PlatformCeiling = manifest.PlatformCeiling,
                },
                Live);
    }

    /// <summary>
    /// The sentinel-gated bundle set of a published identity directory: for each
    /// <c>&lt;source&gt;</c> subdirectory, exactly the bundles its
    /// <see cref="CompletionSentinelFileName"/> lists — an unsealed directory (publish died
    /// before the sentinel) or a listed-but-missing bundle (torn beyond the seal) skips that
    /// WHOLE source, loudly, and the sweep compiles instead. Runs inside the seeding pool's
    /// blocking leg.
    ///
    /// <para>🚨 Skipping one source is the whole point: a seal that is absent — including one the
    /// publisher removes WHILE this pass reads it (#3876) — must never abandon the other sources
    /// under the same identity. The read goes through <see cref="ReadSealLines"/>, which classifies
    /// absence at the open and lets every other I/O failure surface.</para>
    /// </summary>
    /// <param name="identityDirectory">The published identity directory to walk.</param>
    /// <param name="logger">Diagnostics.</param>
    /// <param name="cancellationToken">🚨 The pool leaf's token, checked before every source and
    /// every listed bundle — REQUIRED, never defaulted, so no caller can drop it by omission. This
    /// walk runs as an <c>IIoPool.InvokeBlocking</c> leaf on a network share, one round-trip per
    /// pointer, seal and bundle, and <c>IoPool.Drain</c> joins that leaf before the silo releases
    /// the mesh. The leaf that discarded its token here is the one MeshWeaver#2480's teardown
    /// report named (<c>prebuilt:files=1 [&lt;SeedBundles&gt;b__8]</c>).</param>
    /// <param name="readLines">Test seam: the seal read to perform. Production passes none.</param>
    /// <param name="publicationDirectories">🚨 The publication each source was ALREADY resolved to
    /// by this pass, when the caller took a snapshot (#3461). Two independent resolutions of one
    /// pointer are two publications whenever it moves between them, so a caller that also read the
    /// seal index passes what it read there instead of letting this walk resolve again. Absent —
    /// every other caller — each source is resolved here exactly as before.</param>
    internal static List<string> CompletePublishedBundlesOf(
        string identityDirectory, ILogger? logger, CancellationToken cancellationToken,
        Func<string, string[]>? readLines = null,
        IReadOnlyDictionary<string, string>? publicationDirectories = null,
        BundleShareIo? io = null,
        Action<string>? onSourceSkipped = null)
    {
        io ??= BundleShareIo.Real;
        var bundles = new List<string>();
        foreach (var source in OrdinalListing(io.EnumerateDirectories(identityDirectory), cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // 🚨 #3461: the publication may live in a GENERATION subdirectory this source's
            // pointer names, and every path below is composed under the resolved directory — not
            // under `source`. Resolving and then composing against the source directory would
            // read the flat layout's bytes while reporting the generation's, which during the
            // migration is a silent wrong answer rather than a missing one.
            string sourceDir;
            string? pointerFault = null;
            if (publicationDirectories is not null
                && publicationDirectories.TryGetValue(Path.GetFileName(source)!, out var pinned))
                sourceDir = pinned;
            else
            {
                var pointer = ResolvePublicationPointer(source, cancellationToken, logger, io);
                sourceDir = pointer.Directory;
                pointerFault = pointer.Fault;
            }
            if (SealedBundlesOfPublication(sourceDir, logger, cancellationToken, readLines, io) is { } listed)
            {
                bundles.AddRange(listed);
                // #7015 review — a pointer this walk would not follow (it names a generation that is
                // not on disk, it is empty, unreadable or escaping) means the publication the
                // publisher INTENDED is unknown. The sealed flat fallback is still read — its bytes
                // are a real publication — but what the intended one names was never asked about,
                // so the walk does not count as complete for the offer witness.
                if (pointerFault is not null)
                {
                    logger?.LogWarning(
                        "ShippedPrebuiltBundles: {Source}'s publication pointer was not followed ({Fault}) — "
                        + "its sealed flat publication was read, but the publication the pointer names was "
                        + "not; offer discovery for this source is INCOMPLETE",
                        source, pointerFault);
                    onSourceSkipped?.Invoke(source);
                }
            }
            else
                // #7015 review — a source this walk could not read (unsealed, gone, torn) is one
                // whose bundles were never ASKED about: what they name is unknown, not "nothing".
                onSourceSkipped?.Invoke(sourceDir);
        }
        return bundles;
    }

    /// <summary>
    /// ONE source's sentinel-gated bundles: exactly what the seal of the already-resolved
    /// <paramref name="publicationDirectory"/> lists, or null — loudly — when that publication is
    /// unsealed, gone, or torn beyond its seal. The per-source half of
    /// <see cref="CompletePublishedBundlesOf"/>, and what the cross-identity fallback walk asks of
    /// a source it still NEEDS — and only of those (<c>Doc/Architecture/CiContentBake</c> →
    /// "The published-root walk").
    /// </summary>
    /// <param name="publicationDirectory">The resolved publication directory of one source.</param>
    /// <param name="logger">Diagnostics.</param>
    /// <param name="cancellationToken">The pool leaf's token, checked before every listed bundle.</param>
    /// <param name="readLines">Test seam: the seal read to perform.</param>
    /// <param name="io">The file operations to perform.</param>
    internal static List<string>? SealedBundlesOfPublication(
        string publicationDirectory, ILogger? logger, CancellationToken cancellationToken,
        Func<string, string[]>? readLines, BundleShareIo io)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sourceDir = publicationDirectory;
        var sentinel = Path.Combine(sourceDir, CompletionSentinelFileName);
        // 🚨 #3876: the OPEN decides absence, never a preceding File.Exists. The publisher
        // unseals before it republishes (several times an hour during a release) and retention
        // unseals before it removes an identity, so an existence check here observed a seal
        // that the read then failed to open — and the FileNotFoundException travelled to
        // SeedBundles' outer Catch, which abandons the WHOLE identity's adoption pass. One
        // source being replaced mid-boot made every OTHER sealed source on that identity
        // recompile too. An absent seal is a fact this loop already answers correctly: skip
        // THIS source, loudly, and seed the rest.
        var seal = ReadSealLines(sentinel, readLines ?? io.ReadAllLines);
        if (seal is null)
        {
            // Say WHICH absence: a publication directory that is GONE is a different fact from
            // one that is present and unsealed, and only the second is worth a re-publish. Two
            // literal templates rather than one chosen at runtime — a template that varies is
            // not greppable in Loki and is invisible to the logging analyzers.
            if (io.DirectoryExists(sourceDir))
                logger?.LogWarning(
                    "ShippedPrebuiltBundles: {SourceDirectory} carries no {Sentinel} — the "
                    + "publication is incomplete (it died before the seal, or it is being "
                    + "replaced right now: the publisher removes the seal first and restores it "
                    + "last); NOT seeding it, the sweep compiles instead and the next CI publish "
                    + "re-publishes the source",
                    sourceDir, CompletionSentinelFileName);
            else
                logger?.LogWarning(
                    "ShippedPrebuiltBundles: {SourceDirectory} is gone — its publication "
                    + "directory disappeared while this pass was reading it (retention, or a "
                    + "replace that moved the generation); NOT seeding it, the sweep compiles "
                    + "instead and the next pass reads whatever is published then",
                    sourceDir);
            return null;
        }
        var listed = seal
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .OrderBy(l => l, StringComparer.Ordinal)
            .Select(name => Path.Combine(sourceDir, name))
            .ToList();
        var missing = listed
            .Where(p =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return !io.FileExists(p);
            })
            .ToList();
        if (missing.Count > 0)
        {
            logger?.LogWarning(
                "ShippedPrebuiltBundles: {SourceDirectory} is sealed but {Missing} listed "
                + "bundle(s) are absent (torn publication) — NOT seeding it, the sweep "
                + "compiles instead", sourceDir, missing.Count);
            return null;
        }
        return listed;
    }

    /// <summary>
    /// Install/push-time consumption (#1707 slice 3): seeds from BOTH bundle sources — the
    /// image's shipped <c>prebuilt/</c> directory and the CI-published identity root — restricted
    /// to the caller's type paths. The only boot coupling the seeding core ever had was its
    /// mesh-wide NodeType enumeration; here the caller (a package install's written set, a git
    /// push's affected set) supplies the paths, so the cache is consumable the moment content
    /// lands instead of only at the next boot. Cold, never faults (degrades to "compile as
    /// today"), and validated per assembly by the seeder's framework + dependency-record gates.
    /// </summary>
    public static IObservable<int> SeedForTypes(
        IMessageHub mesh, IReadOnlyCollection<string> typePaths, ILogger? logger,
        string? imageDirectory = null, string? publishedRoot = null)
        => SeedForTypes(mesh, typePaths, logger, imageDirectory, publishedRoot, onCovered: null);

    /// <summary>
    /// <see cref="SeedForTypes(IMessageHub, IReadOnlyCollection{string}, ILogger, string, string)"/>
    /// with a per-path witness: <paramref name="onCovered"/> is invoked once for every NodeType
    /// path this pass BACKED — adopted now, or already current — from the seeder's own pool
    /// threads, so an implementation must be thread-safe.
    ///
    /// <para>🚨 A separate overload rather than one more optional parameter, and every argument
    /// here is REQUIRED. C# bakes a call's full argument list into the CALL SITE, so widening the
    /// shipped signature with an optional parameter is a BINARY break: an assembly compiled
    /// against the old surface still calls the 5-argument form and would fail with
    /// <c>MissingMethodException</c> at runtime — which in this framework means a prebuilt bundle
    /// adopted from an earlier build, exactly the artifact this method exists to serve. Leaving
    /// the overlapping parameters required is what keeps <c>SeedForTypes(mesh, paths, logger)</c>
    /// from becoming ambiguous between the two.</para>
    ///
    /// <para>The count it emits is unchanged and still authoritative; the witness only says WHICH
    /// paths are behind that count, which is the question a bake shortfall raises
    /// (<c>BakeSeedConsumer.Shortfall</c>).</para>
    /// </summary>
    public static IObservable<int> SeedForTypes(
        IMessageHub mesh, IReadOnlyCollection<string> typePaths, ILogger? logger,
        string? imageDirectory, string? publishedRoot,
        Action<string>? onCovered)
        => SeedForTypes(mesh, typePaths, logger, imageDirectory, publishedRoot, onCovered, onMatched: null);

    /// <summary>
    /// <see cref="SeedForTypes(IMessageHub, IReadOnlyCollection{string}, ILogger, string, string, Action{string})"/>
    /// with the SECOND witness exposed: <paramref name="onMatched"/> is invoked once for every
    /// requested path a bundle entry NAMED on this mesh's framework identity — adopted, already
    /// current, or declined per entry — from the seeder's pool threads (thread-safe, like
    /// <paramref name="onCovered"/>). A bundle declined WHOLE on framework identity names nothing:
    /// its entries are another identity's, and "offered" would be a lie the compile gate then acts
    /// on. Same binary-compatibility shape as the overload above: every argument required, so the
    /// shipped call sites keep resolving to the signature they were compiled against.
    /// </summary>
    public static IObservable<int> SeedForTypes(
        IMessageHub mesh, IReadOnlyCollection<string> typePaths, ILogger? logger,
        string? imageDirectory, string? publishedRoot,
        Action<string>? onCovered, Action<string>? onMatched)
        => SeedForTypes(mesh, typePaths, logger, imageDirectory, publishedRoot, onCovered, onMatched,
            onIncomplete: null);

    /// <summary>
    /// <see cref="SeedForTypes(IMessageHub, IReadOnlyCollection{string}, ILogger, string, string, Action{string}, Action{string})"/>
    /// with a COMPLETENESS witness (#7015 review): <paramref name="onIncomplete"/> is invoked, at
    /// most once and with the reason, when this pass did not ask every bundle it should have — a
    /// bundle it could not read (the pass's own fault fold), one with no readable manifest, a
    /// published source it skipped (unsealed, gone, torn), or a hub that is leaving. The pass still
    /// "succeeds" in every one of those cases, so a caller that reads the absence of an
    /// <paramref name="onMatched"/> witness as "no bundle names this type" may do so ONLY when this
    /// witness stayed silent.
    /// </summary>
    public static IObservable<int> SeedForTypes(
        IMessageHub mesh, IReadOnlyCollection<string> typePaths, ILogger? logger,
        string? imageDirectory, string? publishedRoot,
        Action<string>? onCovered, Action<string>? onMatched, Action<string>? onIncomplete)
        => Observable.Defer(() =>
        {
            if (typePaths.Count == 0)
                return Observable.Return(0);
            var configuration = mesh.ServiceProvider.GetService<IConfiguration>();
            var imageDir = imageDirectory
                ?? (configuration?[DirectoryConfigKey] is { Length: > 0 } configured
                    ? configured
                    : DefaultDirectory);
            publishedRoot ??= configuration?[PublishedRootConfigKey];
            var paths = typePaths
                .Where(p => !string.IsNullOrEmpty(p))
                .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);

            // 🚨 #3429 — THE PASS WITNESSES ITSELF PER PATH, so a zero can name the types it left
            // behind AND say which of them a bundle had actually offered. Two sets, because they
            // answer different questions: MATCHED is "a bundle entry named this type", COVERED is
            // "the store now backs it". Sets rather than counters on purpose — a per-entry sum
            // double-counts a type named by two bundles (the image's and the CI-published one), and
            // a diagnostic that reports a wrong denominator is the very failure this whole change
            // is about. Per-subscription (they live inside the Defer), never static, and written
            // from the seeder's pool threads — ConcurrentDictionary for the same reason `onCovered`
            // documents thread-safety. The caller's own witness is chained, never replaced.
            var covered = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            var matched = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            var skippedSources = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            void WitnessCovered(string path)
            {
                covered.TryAdd(path, 0);
                onCovered?.Invoke(path);
            }
            void WitnessMatched(string path)
            {
                matched.TryAdd(path, 0);
                onMatched?.Invoke(path);
            }

            var seeds = new List<IObservable<SeedTally>>
            {
                SeedBundles(mesh, imageDir,
                    ct => ImageBundlesOf(imageDir, ct),
                    logger, paths, WitnessCovered, WitnessMatched),
            };
            var sources = new List<string> { imageDir };
            if (!string.IsNullOrWhiteSpace(publishedRoot))
            {
                var identityDir = Path.Combine(publishedRoot, PrebuiltAssemblySeeder.LiveFrameworkMvid);
                sources.Add(identityDir);
                seeds.Add(SeedBundles(mesh, identityDir,
                    ct => CompletePublishedBundlesOf(identityDir, logger, ct,
                        onSourceSkipped: dir => skippedSources.TryAdd(dir, 0)), logger, paths,
                    WitnessCovered, WitnessMatched));
            }
            return seeds.Concat()
                .Aggregate(default(SeedTally), (total, one) => total + one)
                // 🚨 #3429 — A SHORTFALL SPEAKS. Every other zero-coverage exit in this file already
                // says why AT the moment it happens; this pass's own zero said nothing at all, so
                // "ten matching assemblies on disk, none adopted" read in a log exactly like "no
                // bundles mounted" and a package installed after boot compiled types whose bytes it
                // was standing on. The line is emitted only when the pass covered LESS than it was
                // asked for, and its level is the honest one: a bundle that NAMED a requested type
                // and still did not back it is a failure (Warning); a deployment with no bundle for
                // these types is a fact about the deployment (Information).
                .Do(tally =>
                {
                    if (onIncomplete is not null
                        && DescribeIncompleteDiscovery(tally, skippedSources.Count) is { } incomplete)
                        onIncomplete(incomplete);
                    var uncovered = paths.Where(p => !covered.ContainsKey(p))
                        .OrderBy(p => p, StringComparer.Ordinal)
                        .ToArray();
                    var offered = uncovered.Where(matched.ContainsKey).ToArray();
                    if (DescribeShortfall(tally, uncovered, offered, sources, paths.Count)
                        is not { } shortfall)
                        return;
                    if (IsShortfallAFailure(tally, offered.Length))
                        logger?.LogWarning("ShippedPrebuiltBundles: {Shortfall}", shortfall);
                    else
                        logger?.LogInformation("ShippedPrebuiltBundles: {Shortfall}", shortfall);
                })
                .Select(tally => tally.Covered);
        });

    /// <summary>
    /// Why a pass's offer DISCOVERY is incomplete, or null when every bundle it should have asked
    /// was asked (#7015 review). Pure. A bundle declined WHOLE on framework identity is not here: it
    /// names another identity's entries by design, so asking it is complete.
    /// </summary>
    internal static string? DescribeIncompleteDiscovery(SeedTally tally, int skippedSources)
    {
        var reasons = new List<string>();
        if (tally.Faulted > 0)
            reasons.Add($"{tally.Faulted} bundle source(s) faulted mid-pass");
        // A hollow bundle whose membership is nonetheless KNOWN — one that declares it ships only a
        // module or content (BundleReader.DeclaresNothingToAdopt), or one whose every producer miss
        // names its node path (each witnessed per path) — left nothing unasked. Only the hollow
        // bundles beyond those leave membership unknown. The hollow-delivery report is unaffected.
        var unknownHollow = tally.BundlesHollow - tally.BundlesHollowWithKnownMembership;
        if (unknownHollow > 0)
            reasons.Add($"{unknownHollow} bundle(s) had no readable manifest, stated no framework "
                + "identity, or carried no assemblies without declaring why");
        if (tally.BundlesWithUnattributedMisses > 0)
            reasons.Add($"{tally.BundlesWithUnattributedMisses} producer miss(es) named no node path");
        if (skippedSources > 0)
            reasons.Add($"{skippedSources} published source(s) were skipped (unsealed, gone or torn, or their publication pointer was not followed)");
        if (tally.Leaving > 0)
            reasons.Add("the hub is leaving, so no pass ran");
        return reasons.Count == 0 ? null : string.Join("; ", reasons);
    }

    /// <summary>How many uncovered type paths a shortfall line names before it truncates.</summary>
    private const int NamedUncoveredPaths = 8;

    /// <summary>
    /// Whether a shortfall is a FAILURE (bytes were here and did not land) rather than an absence
    /// (no bundle on this deployment covers these types).
    ///
    /// <para>The discriminator is <paramref name="offeredButUncovered"/> — how many UNCOVERED type
    /// paths a bundle entry had actually named. Such a type was declined per entry, faulted, or
    /// timed out, each a real defect on a mesh that shipped the bytes. Counting PATHS, never bundle
    /// entries: a type named by both the image bundle and the CI-published one contributes two
    /// entries and one path, and a comparison of per-entry sums would misread that as a shortfall
    /// (or hide a real one). A whole bundle declined on framework identity, an unreadable bundle
    /// and a hollow one are failures for the same reason (MeshWeaver#3472: a portal adopting bytes
    /// stamped for another identity is worse than adopting none, and both must be distinguishable
    /// from success).</para>
    /// </summary>
    internal static bool IsShortfallAFailure(SeedTally tally, int offeredButUncovered) =>
        offeredButUncovered > 0
        || tally.BundlesDeclined > 0
        || tally.BundlesHollow > 0
        || tally.Faulted > 0;

    /// <summary>
    /// The operator-facing reason a seeding pass covered less than it was asked for, or null when
    /// it covered everything. PURE — no I/O, no logging — so the reasoning is pinned by a test with
    /// no mesh, which is what keeps "a zero must say why" from regressing into a zero that says
    /// something unhelpful.
    /// </summary>
    /// <param name="tally">What the pass observed.</param>
    /// <param name="uncovered">The requested NodeType paths no bundle backed.</param>
    /// <param name="offeredButUncovered">Of those, the ones a bundle entry DID name — the paths
    /// whose bytes were present and did not land, which is the actionable subset.</param>
    /// <param name="sources">The bundle source directories the pass was pointed at.</param>
    /// <param name="requested">How many distinct NodeType paths the pass was asked for. Passed in
    /// rather than derived: <see cref="SeedTally.Covered"/> counts bundle ENTRIES, and a type named
    /// by two sources would inflate a derived denominator (Copilot review, #3483).</param>
    internal static string? DescribeShortfall(
        SeedTally tally, IReadOnlyCollection<string> uncovered,
        IReadOnlyCollection<string> offeredButUncovered, IReadOnlyCollection<string> sources,
        int requested)
    {
        if (uncovered.Count == 0)
            return null;

        var named = string.Join(", ", uncovered.Take(NamedUncoveredPaths));
        if (uncovered.Count > NamedUncoveredPaths)
            named += $", … (+{uncovered.Count - NamedUncoveredPaths} more)";
        var where = sources.Count == 0 ? "(none)" : string.Join(", ", sources);
        var head =
            $"adopted no prebuilt assembly for {uncovered.Count} of {requested} "
            + $"requested NodeType(s) — {named}. ";

        if (tally.Leaving > 0)
            return head
                + "This hub is LEAVING (#3129), so no adoption pass ran on it; the next generation "
                + "seeds its own bundles and these types compile here in the meantime.";

        if (tally.SourcesPresent == 0)
            return head
                + $"No bundle source directory exists on this deployment ({where}) — there was "
                + "nowhere to look, so these types compile in-mesh. Configure "
                + $"{DirectoryConfigKey} (bundles shipped in the image) or {PublishedRootConfigKey} "
                + "(the CI-published, framework-identity-keyed root) if this deployment is meant to "
                + "consume a bake.";

        if (tally.BundlesSeen == 0)
            return head
                + $"{tally.SourcesPresent} bundle source(s) exist ({where}) but hold no bundle for "
                + $"framework identity {PrebuiltAssemblySeeder.LiveFrameworkMvid} — nothing was "
                + "published for this build, so these types compile in-mesh.";

        if (offeredButUncovered.Count == 0)
            return head
                + $"All {tally.BundlesSeen} bundle(s) under {where} name only NodeTypes OUTSIDE "
                + "this set, so none of these types was ever a candidate. Either the bake did not "
                + "cover this package, or the paths it baked differ from the paths this install "
                + "wrote — compare the bundle manifests' node paths with the names above.";

        return head
            + $"A bundle entry under {where} DID name {offeredButUncovered.Count} of them "
            + $"({string.Join(", ", offeredButUncovered.Take(NamedUncoveredPaths))}) across "
            + $"{tally.BundlesSeen} bundle(s), so those bytes were present and did not land"
            + (tally.BundlesDeclined > 0
                ? $"; {tally.BundlesDeclined} bundle(s) were declined WHOLE on framework identity "
                  + $"(live: {PrebuiltAssemblySeeder.LiveFrameworkMvid})"
                : string.Empty)
            + (tally.BundlesHollow > 0 ? $"; {tally.BundlesHollow} carried no assemblies" : string.Empty)
            + (tally.Faulted > 0 ? $"; {tally.Faulted} could not be read" : string.Empty)
            + ". The per-entry decline is logged above with its reason.";
    }

    /// <summary>
    /// What one seeding pass did, split by the only distinction that matters operationally:
    /// assemblies this pass actually ADOPTED (bytes uploaded, record stamped, the type's hub
    /// activated to do it) versus assemblies that were ALREADY CURRENT and therefore cost nothing.
    ///
    /// <para>The split has to be reported, not just acted on. MeshWeaver.Deploy <c>deploy/aks/values.aks.yaml</c>
    /// makes the boot coverage report the replacement for the retired bake readiness gate — "an
    /// identity mismatch declines every bundle wholesale and shows up as a coverage collapse in the
    /// logs on the FIRST pod of a bad roll". A skip-when-current optimisation that reported only
    /// the newly-adopted count would drive that number to zero on every healthy steady-state boot
    /// and destroy the signal. <see cref="Covered"/> is therefore what callers see, and the log
    /// names both halves.</para>
    /// </summary>
    internal readonly record struct SeedTally(int Adopted, int AlreadyCurrent, int FilteredOut = 0)
    {
        /// <summary>Assemblies this bundle has BACKED on the store — adopted now or already there.
        /// This is the coverage number; it is unchanged by the skip optimisation.</summary>
        public int Covered => Adopted + AlreadyCurrent;

        /// <summary>Bundle SOURCES this pass was pointed at (the image's <c>prebuilt/</c>, the
        /// CI-published identity directory) — the denominator of "was there anywhere to look".</summary>
        public int SourcesConsulted { get; init; }

        /// <summary>…of those, the ones that exist on disk.</summary>
        public int SourcesPresent { get; init; }

        /// <summary>Bundle files opened.</summary>
        public int BundlesSeen { get; init; }

        /// <summary>Bundles declined WHOLE on framework identity.</summary>
        public int BundlesDeclined { get; init; }

        /// <summary>Bundles carrying no assemblies (or no readable manifest).</summary>
        public int BundlesHollow { get; init; }

        /// <summary>…of those, the ones whose MEMBERSHIP is nonetheless known (#7015 review): the
        /// manifest declares a module or content and records no misses, or every producer miss it
        /// records names its node path. Discovery completeness subtracts these; the hollow-delivery
        /// report does not.</summary>
        public int BundlesHollowWithKnownMembership { get; init; }

        /// <summary>Producer misses (<c>Manifest.Misses</c>) that name no node path, so which types
        /// their bundle is short of is unknown (#7015 review). Attributable misses are witnessed
        /// per path instead and never counted here.</summary>
        public int BundlesWithUnattributedMisses { get; init; }

        /// <summary>Bundles that could not be read, plus whole sources that faulted.</summary>
        public int Faulted { get; init; }

        /// <summary>Sources skipped because this hub is LEAVING (#3129).</summary>
        public int Leaving { get; init; }

        public static SeedTally operator +(SeedTally left, SeedTally right) =>
            new(left.Adopted + right.Adopted, left.AlreadyCurrent + right.AlreadyCurrent,
                left.FilteredOut + right.FilteredOut)
            {
                SourcesConsulted = left.SourcesConsulted + right.SourcesConsulted,
                SourcesPresent = left.SourcesPresent + right.SourcesPresent,
                BundlesSeen = left.BundlesSeen + right.BundlesSeen,
                BundlesDeclined = left.BundlesDeclined + right.BundlesDeclined,
                BundlesHollow = left.BundlesHollow + right.BundlesHollow,
                BundlesHollowWithKnownMembership = left.BundlesHollowWithKnownMembership + right.BundlesHollowWithKnownMembership,
                BundlesWithUnattributedMisses = left.BundlesWithUnattributedMisses + right.BundlesWithUnattributedMisses,
                Faulted = left.Faulted + right.Faulted,
                Leaving = left.Leaving + right.Leaving,
            };
    }

    /// <summary>
    /// The NodeType nodes this mesh holds, as one snapshot: the PATHS (which types exist at all)
    /// and, when the snapshot came from the mesh-wide enumeration, the NODES themselves.
    ///
    /// <para>The nodes are what make the deviation check possible — a node carries its
    /// <see cref="MeshNode.Version"/> and its <see cref="NodeTypeDefinition"/>, which together are
    /// the entire record half of "has this bundle entry already been adopted". They come for free:
    /// the boot path already ran this exact query for the paths and threw the rest away.</para>
    ///
    /// <para>An EMPTY <see cref="Nodes"/> map means "no record snapshot available", and the
    /// deviation check then answers "deviates" for everything — the install/push caller
    /// (<see cref="SeedForTypes(IMessageHub, System.Collections.Generic.IReadOnlyCollection{string}, Microsoft.Extensions.Logging.ILogger, string, string)"/>) supplies paths rather than a query, and it is called precisely
    /// when content just changed, so re-adopting is the right answer there anyway.</para>
    /// </summary>
    private sealed record TypeSnapshot(
        ImmutableHashSet<string> Paths,
        ImmutableDictionary<string, MeshNode> Nodes);

    /// <summary>The shared seeding core: the bundle files <paramref name="enumerateBundles"/>
    /// resolves (on the pool's blocking leg), through the one bundle pipeline.
    /// <paramref name="typePathFilter"/> replaces the mesh-wide NodeType enumeration when the
    /// caller already knows which types it is consuming for (#1707 slice 3).
    /// <paramref name="onMatched"/> witnesses every type path a bundle entry NAMED, before anything
    /// can decline it — the half that lets a shortfall say whether the bytes were even here.
    ///
    /// <para>🚨 <paramref name="enumerateBundles"/> TAKES the pool leaf's token (MeshWeaver#2480).
    /// It was a <c>Func&lt;List&lt;string&gt;&gt;</c> run as <c>pool.InvokeBlocking(_ =&gt;
    /// enumerateBundles())</c>, so the walk of the bundle share — one network round-trip per
    /// pointer, seal and bundle — could not see the drain's cancel. <c>IoPool.Drain</c> joins
    /// blocking leaves on their own idle signal, so that leaf held the silo's teardown join to its
    /// full budget: the production report read
    /// <c>Did NOT report: prebuilt:files=1 [ShippedPrebuiltBundles+&lt;&gt;c__DisplayClass24_0.&lt;SeedBundles&gt;b__8]</c>,
    /// and <c>b__8</c> is that lambda. The delegate is now handed straight to the pool, so there is
    /// no call site left at which the token can be discarded.</para></summary>
    private static IObservable<SeedTally> SeedBundles(
        IMessageHub mesh, string dir, Func<CancellationToken, List<string>> enumerateBundles, ILogger? logger,
        ImmutableHashSet<string>? typePathFilter = null, Action<string>? onCovered = null,
        Action<string>? onMatched = null, AdoptionContext? context = null)
        => Observable.Defer(() =>
        {
            // 🚨 #3129 — NO ADOPTION PASS STARTS ON A HUB THAT IS LEAVING. Every route into
            // seeding converges here (boot, on-demand from the compile watcher, a push's recompile,
            // an install), and every one of them stamps NodeType nodes the whole deployment
            // shares. A pod under SIGTERM is not the pod that will serve those types; on the roll
            // measured in #3129 the terminating pod re-ran this pass on every access for 25
            // minutes, and each run replaced the live build's coordinates with a stale bundle's,
            // which the owner then refused and cleared. Answering 0 — "nothing adopted", the
            // caller's ordinary compile-instead signal — is the same rule #3109 gave
            // BuildupActions. A pass already in flight stops at its next node boundary: each
            // PrebuiltAssemblySeeder.Seed re-asks at subscribe time.
            if (mesh.IsLeaving())
            {
                logger?.LogInformation(
                    "ShippedPrebuiltBundles: this hub is LEAVING (#3129: shutting down, or hosted by a "
                    + "process that has begun stopping) — no adoption pass starts on it; the next "
                    + "generation seeds its own bundles");
                return Observable.Return(default(SeedTally) with { SourcesConsulted = 1, Leaving = 1 });
            }

            if (!Directory.Exists(dir))
            {
                logger?.LogDebug(
                    "ShippedPrebuiltBundles: no bundle directory at {Directory} — nothing to seed", dir);
                return Observable.Return(default(SeedTally) with { SourcesConsulted = 1 });
            }

            var meshService = mesh.ServiceProvider.GetService<IMeshService>();
            if (meshService is null && typePathFilter is null)
            {
                logger?.LogDebug("ShippedPrebuiltBundles: no IMeshService registered — nothing to seed");
                return Observable.Return(default(SeedTally)
                    with { SourcesConsulted = 1, SourcesPresent = 1 });
            }
            var accessService = mesh.ServiceProvider.GetService<AccessService>();
            var pool = mesh.ServiceProvider.GetRequiredService<IoPoolRegistry>().Get("prebuilt:files");
            var store = mesh.ServiceProvider.GetService<IAssemblyStore>() ?? NullAssemblyStore.Instance;
            var startedAt = DateTimeOffset.UtcNow;

            // ONE enumeration of the NodeType nodes this mesh actually holds — the filter that
            // keeps a bundle for content this deployment never imported (an image ships one
            // content set; a mesh serves a subset) from parking the boot on per-path waits for
            // nodes that do not exist. A caller-supplied set (install/push) skips the query.
            //
            // 🚨 The NODES are kept, not just their paths. The same snapshot then answers the far
            // more valuable question — "has this entry already been adopted?" — from the record it
            // was already carrying. Keeping it costs nothing; throwing it away cost 43 hub
            // activations and 13.5 s on every memex-cloud boot.
            var snapshot = typePathFilter is not null
                ? Observable.Return(new TypeSnapshot(
                    typePathFilter, ImmutableDictionary<string, MeshNode>.Empty))
                : meshService!
                    .Query<MeshNode>(MeshQueryRequest
                        // Every NodeType definition — a catalog, mesh-wide by nature (#3202).
                        .FromQuery(MeshWideQuery.OfType(MeshNode.NodeTypePath)))
                    .Take(1)
                    .Timeout(EnumerationBudget)
                    .Select(change =>
                    {
                        var nodes = change.Items
                            .Where(n => !string.IsNullOrEmpty(n.Path))
                            .GroupBy(n => n.Path!, StringComparer.OrdinalIgnoreCase)
                            .ToImmutableDictionary(
                                g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
                        return new TypeSnapshot(
                            nodes.Keys.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase), nodes);
                    });

            // 🚨 System-scoped end-to-end: reading NodeType records across every partition and
            // stamping adopted builds is framework infrastructure, exactly like the sweep this
            // runs in front of.
            //
            // 🚨 RunAsSystem, never `Observable.Using(AccessContextScope.AsSystem, …)` (#1444/#1790).
            // `AccessContextScope.AsSystem(x)` IS `x.ImpersonateAsSystem()`, so the helper hides the
            // shape rather than changing it: `Using` opens the AsyncLocal on the SUBSCRIBING thread
            // and disposes it wherever the inner observable terminates — here an IoPool thread —
            // leaving the bootstrap subscriber latched as `system-security`. RunAsSystem opens and
            // closes inside one Subscribe; the whole cold pipeline below stays in the work factory,
            // so the IoPool work and every stamp write are still issued as System.
            return accessService.RunAsSystem(
                    () => pool
                        // The listing, then each bundle's manifest, in one blocking leaf: the manifests
                        // decide which entries a newer bundle supersedes (#7878) and are handed on, so
                        // each manifest is still read once per pass. The listing's end is stamped
                        // BEFORE the manifest reads, so those reads stay in the bundle-pass phase
                        // where they were timed before.
                        .InvokeBlocking(ct =>
                        {
                            var listed = enumerateBundles(ct);
                            var listedAt = DateTimeOffset.UtcNow;
                            return (Read: WithManifests(listed, logger, ct), ListedAt: listedAt);
                        })
                        .SelectMany(pass =>
                        {
                            var read = pass.Read;
                            var bundles = read.Select(r => r.Bundle).ToList();
                            // First wins on a repeated path — a walk that lists a bundle twice keeps
                            // seeding it twice, as before, instead of faulting the pass.
                            var manifests = read
                                .Where(r => r.Manifest is not null)
                                .GroupBy(r => r.Bundle, StringComparer.Ordinal)
                                .ToDictionary(g => g.Key, g => g.First().Manifest, StringComparer.Ordinal);
                            var superseded = SupersededEntries(read);
                            if (!superseded.IsEmpty)
                                logger?.LogInformation(
                                    "ShippedPrebuiltBundles: {Entries} bundle entry(ies) in {Bundles} bundle(s) "
                                    + "under {Directory} are superseded by a newer module version of the same "
                                    + "NodeType in another bundle of this pass — not seeded (#7878)",
                                    superseded.Values.Sum(v => v.Count), superseded.Count, dir);
                            // 🚨 The two phases are timed APART: the share walk that LISTS the bundles
                            // and the pass that JUDGES them have different costs and different
                            // fixes, and one total hid which one ate a pod's boot for two releases.
                            var listedAt = pass.ListedAt;
                            if (bundles.Count == 0)
                            {
                                logger?.LogDebug(
                                    "ShippedPrebuiltBundles: {Directory} holds no bundles", dir);
                                return Observable.Return(default(SeedTally)
                                    with { SourcesConsulted = 1, SourcesPresent = 1 });
                            }

                            return snapshot
                                .SelectMany(existing => bundles
                                    .Select(bundle => SeedBundle(
                                        mesh, pool, store, bundle, existing, logger, onCovered,
                                        onMatched, context,
                                        manifests.GetValueOrDefault(bundle),
                                        superseded.GetValueOrDefault(bundle)))
                                    .Concat()
                                    .Aggregate(default(SeedTally), (total, one) => total + one)
                                    .Do(tally =>
                                    {
                                        // 🚨 THE UNITS ARE BUNDLE ENTRIES (#3703). This counts
                                        // ASSEMBLIES whose bytes are on the store — two bundles may
                                        // legitimately name the same NodeType — and it says nothing
                                        // about how many NodeTypes a later reader will find current,
                                        // because that reader judges each type from its RECORD. The
                                        // two were read as one population on memex's 2026-09-08
                                        // 00:31 boot ("78 adopted" against the sweep's "baked=5"),
                                        // so the line now names its own denominator.
                                        logger?.LogInformation(
                                            "ShippedPrebuiltBundles: {Covered} prebuilt assembly(ies) from "
                                            + "{Bundles} shipped bundle(s) under {Directory} are backed by "
                                            + "the assembly store — {Adopted} adopted now, {Current} already "
                                            + "current and skipped WITHOUT activating their NodeType hubs — "
                                            + "in {Elapsed} (share walk {WalkElapsed}, bundle pass "
                                            + "{BundlePassElapsed}). Counted in ASSEMBLIES (bundle entries — two "
                                            + "bundles may name one NodeType); the bake sweep's counts are "
                                            + "over NODETYPES judged from their records, so the two are not "
                                            + "the same population and a difference between them is not a "
                                            + "disagreement (#3703)",
                                            tally.Covered, bundles.Count, dir, tally.Adopted,
                                            tally.AlreadyCurrent, DateTimeOffset.UtcNow - startedAt,
                                            listedAt - startedAt, DateTimeOffset.UtcNow - listedAt);
                                        // 🚨 A mount that backed NOTHING needs its reason at the SAME level as
                                        // the summary, or the summary is unactionable. "0 of N, 0 declined" has
                                        // exactly one cause left once identity is ruled out: every bundle named
                                        // only NodeTypes absent from this mesh, and the per-bundle line saying so
                                        // is LogDebug — invisible wherever this actually matters (CI and prod both
                                        // run at Information). Diagnosing one 0-of-37 boot on the Education gate
                                        // cost a source read of this file to learn the filter even existed, which
                                        // is precisely what the "Loud, so an operator can see WHY an image that
                                        // ships bundles still compiled" comment below is meant to prevent.
                                        // ONE aggregate line, only in the pathological case — never per bundle.
                                        if (tally.Covered == 0 && tally.FilteredOut > 0)
                                            logger?.LogInformation(
                                                "ShippedPrebuiltBundles: nothing was backed, and {Filtered} of "
                                                + "{Bundles} bundle(s) under {Directory} named only NodeTypes this "
                                                + "mesh does not hold. This mesh's NodeType snapshot carries "
                                                + "{Types} path(s). A snapshot of 0 means the content is not "
                                                + "imported YET, which is normal for a mesh that installs after "
                                                + "boot: adoption then depends entirely on the install-time "
                                                + "re-seed (IPrebuiltAssemblyConsumer.SeedForTypes), not on this "
                                                + "pass. Any bundle NOT counted here exited for a reason already "
                                                + "logged above (identity decline, hollow bundle, fault). The "
                                                + "sweep compiles whatever stays uncovered",
                                                tally.FilteredOut, bundles.Count, dir, existing.Paths.Count);
                                    })
                                    .Select(tally => tally with
                                    {
                                        SourcesConsulted = 1,
                                        SourcesPresent = 1,
                                        BundlesSeen = bundles.Count,
                                    }));
                        }))
                // 🚨 The POOL ended this pass (#2480): its drain cancelled the leaf, or refused it
                // because it was already draining. That is teardown, not a seeding failure, and it
                // must not be reported as one — "seeding failed, the sweep will compile instead"
                // would be false on a process that is stopping. It is the same fact #3129 records
                // for a pass that never started on a leaving hub, so it is counted the same way.
                .Catch<SeedTally, OperationCanceledException>(_ =>
                {
                    logger?.LogInformation(
                        "ShippedPrebuiltBundles: the seeding pass over {Directory} was cancelled by "
                        + "its I/O pool (the pool is draining for teardown) — nothing more is adopted "
                        + "on this process; the next generation seeds its own bundles", dir);
                    return Observable.Return(default(SeedTally)
                        with { SourcesConsulted = 1, SourcesPresent = 1, Leaving = 1 });
                })
                // The seeding is an optimisation in front of the sweep — a fault here must degrade
                // to "compile as today", never hold or fail the boot. Loud, so an operator can see
                // WHY an image that ships bundles still compiled.
                .Catch<SeedTally, Exception>(ex =>
                {
                    logger?.LogWarning(ex,
                        "ShippedPrebuiltBundles: seeding failed — the sweep will compile instead "
                        + "(the shipped bundles under {Directory} were not adopted)", dir);
                    return Observable.Return(default(SeedTally)
                        with { SourcesConsulted = 1, SourcesPresent = 1, Faulted = 1 });
                });
        });

    /// <summary>
    /// One bundle: read its MANIFEST, gate on the framework MVID once, and seed only the entries
    /// that actually deviate from what the mesh already records and the store already holds.
    ///
    /// <para>🚨 <b>Manifest first, payload last.</b> The manifest is a few KB naming every entry's
    /// node path and dependency record; the assemblies are the bundle's entire weight. Reading the
    /// manifest alone is enough to answer the whole adoption question, so a bundle whose types are
    /// all current is answered without decompressing a single assembly — on top of the per-type hub
    /// activation and store upload that <see cref="PrebuiltAssemblySeeder.Seed(MeshWeaver.Messaging.IMessageHub, string, byte[], byte[], string, Microsoft.Extensions.Logging.ILogger, System.Collections.Generic.IReadOnlyDictionary{string, string}, string)"/> would cost.</para>
    ///
    /// <para>Emits the tally; folds its own faults to zero.</para>
    /// </summary>
    /// <summary>Each listed bundle with its manifest, read on the calling blocking leaf. A bundle
    /// whose manifest cannot be read carries null here and is read (and reported) again by
    /// <see cref="SeedBundle"/>, exactly as before — this read only informs the supersession rule.</summary>
    private static List<(string Bundle, Plugin.Packaging.BundleReader.Manifest? Manifest)> WithManifests(
        List<string> bundles, ILogger? logger, CancellationToken cancellationToken)
    {
        var read = new List<(string, Plugin.Packaging.BundleReader.Manifest?)>(bundles.Count);
        foreach (var bundle in bundles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Plugin.Packaging.BundleReader.Manifest? manifest = null;
            try
            {
                manifest = Plugin.Packaging.BundleReader.ReadManifest(bundle);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogDebug(ex,
                    "ShippedPrebuiltBundles: manifest of {Bundle} unreadable before the pass — it takes "
                    + "no part in the supersession rule", Path.GetFileName(bundle));
            }
            read.Add((bundle, manifest));
        }
        return read;
    }

    /// <summary>
    /// 🚨 <b>A bundle entry SUPERSEDED by a newer module version of the same NodeType in this
    /// pass</b> (MeshWeaver.Plugins#7878). One pass reads every sealed source under the identity in
    /// ordinal order, and a package that MOVED between repositories leaves its old source's sealed
    /// publication behind: the same NodeType is then named by the old source's bundle at the
    /// version it had when it left and by the new source's bundle at the current one. The old
    /// entry can only lose — the owner declines it before writing as soon as the live record names
    /// the newer build (one Information line per type per pass), and that decline is handed to the
    /// sync reconciler as if the type's own source were behind. This rule takes such an entry out
    /// of the pass before it is attempted.
    ///
    /// <para>Superseded means: ANOTHER bundle that states the SAME framework identity names the same node
    /// path at a STRICTLY newer module version (<see cref="Plugin.Packaging.BundleReader.Manifest.ModuleVersionOf"/>).
    /// An entry whose version, or every rival's, cannot be read is never superseded — unknown is
    /// not older — and equal versions keep both, exactly as before. Pure: it reads only the
    /// manifests it is given.</para>
    /// </summary>
    /// <param name="manifests">Every bundle of the pass with its manifest (null when unreadable).</param>
    /// <returns>Bundle path → the node paths of that bundle a newer bundle supersedes. Bundles with
    /// nothing superseded are absent.</returns>
    internal static ImmutableDictionary<string, ImmutableHashSet<string>> SupersededEntries(
        IReadOnlyList<(string Bundle, Plugin.Packaging.BundleReader.Manifest? Manifest)> manifests)
    {
        var stated = manifests
            .Where(m => m.Manifest is { Assemblies: not null } man && !string.IsNullOrWhiteSpace(man.FrameworkMvid))
            .SelectMany(m => m.Manifest!.Assemblies!
                .Where(a => !string.IsNullOrEmpty(a.NodePath))
                .Select(a => (m.Bundle, a.NodePath, Identity: m.Manifest.FrameworkMvid!,
                    Version: ComparableModuleVersion(m.Manifest.ModuleVersionOf(a)))))
            .ToList();
        // Only a rival of the SAME framework identity supersedes: bundles of different identities
        // are judged by different gates (the cross-identity fallback, a misplaced bundle), so one
        // can never decide the other is not worth attempting.
        var newest = stated
            .Where(e => e.Version is not null)
            .GroupBy(e => (Path: e.NodePath.ToUpperInvariant(), e.Identity))
            .ToDictionary(g => g.Key, g => g.Max(e => e.Version)!);
        return stated
            .Where(e => e.Version is not null
                && newest.TryGetValue((e.NodePath.ToUpperInvariant(), e.Identity), out var top) && e.Version < top)
            .GroupBy(e => e.Bundle, StringComparer.Ordinal)
            .ToImmutableDictionary(
                g => g.Key,
                g => g.Select(e => e.NodePath).ToImmutableHashSet(StringComparer.OrdinalIgnoreCase),
                StringComparer.Ordinal);
    }

    /// <summary>A module version as a comparable <see cref="Version"/> (<c>4.13.1</c>,
    /// <c>4.13.1-ci.5</c> and <c>4.13.1+abc</c> all read as 4.13.1), or null when it is absent or
    /// not a dotted number.</summary>
    internal static Version? ComparableModuleVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return null;
        var core = version.Trim().Split('-', '+')[0];
        return Version.TryParse(core, out var parsed) ? parsed : null;
    }

    private static IObservable<SeedTally> SeedBundle(
        IMessageHub mesh,
        IIoPool pool,
        IAssemblyStore store,
        string bundlePath,
        TypeSnapshot snapshot,
        ILogger? logger,
        Action<string>? onCovered = null,
        Action<string>? onMatched = null,
        AdoptionContext? context = null,
        Plugin.Packaging.BundleReader.Manifest? preRead = null,
        ImmutableHashSet<string>? superseded = null)
        => pool
            // atomic-blocking-leaf: one zip open and one manifest entry read from one bundle file —
            // skipped when the pass already read it for the supersession rule (#7878).
            .InvokeBlocking(_ => preRead ?? Plugin.Packaging.BundleReader.ReadManifest(bundlePath))
            .SelectMany(manifest =>
            {
                // 🚨 #7015 review — NO MANIFEST is HOLLOW, never a framework decline. A readable ZIP
                // without meshweaver/manifest.json states no identity and names no entries, so the
                // identity gate below would "decline" it as another framework's and the pass would
                // read as complete although it never learned what the bundle carries. Hollow is
                // the one tally that says "this bundle's membership is unknown".
                // The same holds for a manifest that states NO framework identity: it is not
                // another framework's bundle (a known foreign identity still declines below), it is
                // one whose identity — and so whether its entries are for this mesh — is unknown.
                if (manifest is null || string.IsNullOrWhiteSpace(manifest.FrameworkMvid))
                {
                    logger?.LogWarning(
                        "ShippedPrebuiltBundles: bundle {Bundle} has no readable manifest or states no "
                        + "framework identity — what it names is unknown; counted HOLLOW (offer discovery "
                        + "incomplete), not declined",
                        Path.GetFileName(bundlePath));
                    return Observable.Return(default(SeedTally) with { BundlesHollow = 1 });
                }

                // The whole-bundle gate: the exact identity gate as before when no policy context
                // is in play (the image's own bundles, the install-time re-seed); otherwise the
                // strictness policy, whose Adopt may still require the per-assembly link check.
                var decision = context is null
                    ? (PrebuiltAssemblySeeder.DeclineReason(manifest?.FrameworkMvid) is { } exactReason
                        ? new AdoptionDecision(AdoptionVerdict.Decline, exactReason, LinkCheckRequired: false)
                        : new AdoptionDecision(AdoptionVerdict.Adopt, "this framework identity", LinkCheckRequired: false))
                    : context.Decide(manifest);
                if (!decision.Adopts)
                {
                    logger?.LogInformation(
                        "ShippedPrebuiltBundles: bundle {Bundle} DECLINED whole: {Reason} — "
                        + "the sweep compiles instead", Path.GetFileName(bundlePath), decision.Reason);
                    return Observable.Return(default(SeedTally) with { BundlesDeclined = 1 });
                }

                // 🚨 #7015 review — a producer MISS names a type the bundle is FOR but carries no
                // bytes for, whatever else the bundle carries. That type is a module's content as
                // surely as one whose entry is present, so it is witnessed exactly like a matched
                // entry (and, never covered, shows in the shortfall). Only that type is affected: the
                // rest of the bundle adopts as before. A miss this reader cannot attribute to a node
                // path leaves membership unknown, and the pass says so.
                var unattributedMisses = 0;
                foreach (var miss in manifest!.Misses ?? [])
                {
                    // The registry also reports a module-file divergence as a miss
                    // ("module '<name>': …"). It names no NodeType, so it neither witnesses nor
                    // leaves membership unknown.
                    if (Plugin.Packaging.BundleReader.IsModuleMiss(miss))
                        continue;
                    if (Plugin.Packaging.BundleReader.MissedNodePath(miss) is not { } missed)
                        unattributedMisses++;
                    else if (snapshot.Paths.Contains(missed))
                        onMatched?.Invoke(missed);
                }
                if (unattributedMisses > 0)
                    logger?.LogWarning(
                        "ShippedPrebuiltBundles: bundle {Bundle} records {Count} producer miss(es) that "
                        + "name no node path — which types it is short of is unknown; offer discovery "
                        + "is INCOMPLETE", Path.GetFileName(bundlePath), unattributedMisses);
                return Admitted().Select(t => unattributedMisses == 0
                    ? t
                    : t with { BundlesWithUnattributedMisses = t.BundlesWithUnattributedMisses + unattributedMisses });

                IObservable<SeedTally> Admitted()
                {
                // A tolerant adoption stamps LIVE dependency ids (the assembly the bytes bind to
                // here), so "already current" and the stamp agree — see PrebuiltAdoptionPolicy.LiveStampOf.
                IReadOnlyDictionary<string, string>? DependenciesToStamp(IReadOnlyDictionary<string, string>? recorded)
                    => decision.LinkCheckRequired && context is not null
                        ? PrebuiltAdoptionPolicy.LiveStampOf(recorded, context.LiveDependencyIdOf, context.LiveToolchainId)
                        : recorded;
                if (manifest!.Assemblies is not { Count: > 0 } assemblies)
                {
                    // #7015 review — a module-only or content-only bundle with no producer misses is
                    // a valid, COMPLETE delivery (the rule BundleOffering.ClassifyEmpty states for
                    // the registry lane): it names no NodeType, so it leaves no membership unknown.
                    // It still counts hollow for the shortfall report, exactly as before.
                    var declaredEmpty = Plugin.Packaging.BundleReader.DeclaresNothingToAdopt(manifest);
                    // Its membership is known when it declares a module/content-only delivery, or
                    // when every miss it records was attributed to a node path above (#7015 review).
                    var membershipKnown = declaredEmpty
                        || (manifest.Misses is { Count: > 0 } && unattributedMisses == 0);
                    // 🚨 On a require-prebuilt mesh an empty bundle is an ERROR, loudly named: the
                    // types it should have covered will not compile here (that is the flag's whole
                    // point), so "nothing to adopt" is not a degraded-but-fine state — it is the
                    // distribution lane shipping a hollow artifact, and the fix is a rebake of the
                    // bundle for this identity, never anything on this mesh. The sweep itself
                    // continues either way: one hollow bundle must not stop the good ones from
                    // seeding (#2193 §A).
                    if (PrebuiltAssemblySeeder.RequirePrebuilt(mesh.ServiceProvider))
                        logger?.LogError(
                            "ShippedPrebuiltBundles: bundle {Bundle} carries no assemblies (or no "
                            + "readable manifest) and this mesh sets {Key} — the types it should "
                            + "cover on framework {Identity} will NOT compile here. Fix: rebake and "
                            + "republish the bundle for this framework identity (MeshWeaver#2193).",
                            Path.GetFileName(bundlePath),
                            PrebuiltAssemblySeeder.RequirePrebuiltConfigKey,
                            PrebuiltAssemblySeeder.LiveFrameworkMvid);
                    else
                        logger?.LogWarning(
                            "ShippedPrebuiltBundles: bundle {Bundle} carries no assemblies (or no "
                            + "readable manifest) — nothing to adopt", Path.GetFileName(bundlePath));
                    return Observable.Return(default(SeedTally) with
                    {
                        BundlesHollow = 1,
                        BundlesHollowWithKnownMembership = membershipKnown ? 1 : 0,
                    });
                }

                var present = assemblies
                    .Where(a => snapshot.Paths.Contains(a.NodePath))
                    .ToList();
                if (present.Count < assemblies.Count)
                    logger?.LogDebug(
                        "ShippedPrebuiltBundles: bundle {Bundle} names {Absent} NodeType(s) this "
                        + "mesh does not hold — skipped (an image ships one content set; a mesh "
                        + "serves a subset)",
                        Path.GetFileName(bundlePath), assemblies.Count - present.Count);
                if (present.Count == 0)
                    // 🚨 COUNTED, not just skipped. Every other zero-coverage exit here — an
                    // identity decline, a hollow bundle, a fault — already says so at Information
                    // or louder. This one is the silent one, so it is the only one the aggregate
                    // line below may attribute a zero to; a bare `default` would make "0 covered"
                    // indistinguishable from "0 covered because everything was DECLINED", and the
                    // line would then assert the opposite of what happened.
                    return Observable.Return(new SeedTally(0, 0, FilteredOut: 1));

                // 🚨 #3429 — every entry that NAMED a requested type is witnessed HERE, before
                // anything can decline it. That is what separates "the bytes were never here" from
                // "the bytes were here and did not land" — the distinction a shortfall line could
                // otherwise only guess at, and the guess that cost #3429 its investigation.
                if (onMatched is not null)
                    foreach (var entry in present)
                        onMatched(entry.NodePath);

                // 🚨 #7878 — an entry a newer bundle of this pass supersedes is not attempted: the
                // owner would only decline it (and hand that decline to the sync reconciler). It is
                // still witnessed above — the bytes WERE here; the newer bundle covers the type.
                if (superseded is { Count: > 0 })
                {
                    var current = present.Where(a => !superseded.Contains(a.NodePath)).ToList();
                    if (current.Count < present.Count)
                        logger?.LogDebug(
                            "ShippedPrebuiltBundles: bundle {Bundle}: {Superseded} NodeType(s) are "
                            + "superseded by a newer module version in another bundle of this pass — not seeded",
                            Path.GetFileName(bundlePath), present.Count - current.Count);
                    if (current.Count == 0)
                        return Observable.Return(default(SeedTally));
                    present = current;
                }

                // Sequential (Concat, never Merge) for the same reason NodeTypeBakeStatus.Probe is:
                // the store is typically a shared network volume or blob container, and a fan-out
                // of lookups across every type at startup is the cold burst this whole mechanism
                // exists to remove. Each probe is a glob or a blob-exists.
                return present
                    .Select(entry => IsAlreadyCurrent(store, snapshot, mesh, entry, logger, DependenciesToStamp(entry.Dependencies))
                        .Select(current => (Entry: entry, Current: current)))
                    .Concat()
                    .ToList()
                    .SelectMany(checks =>
                    {
                        var deviating = checks
                            .Where(c => !c.Current)
                            .Select(c => c.Entry.NodePath)
                            .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
                        var alreadyCurrent = checks.Count - deviating.Count;
                        // An already-current entry is COVERED — the store holds its bytes under the
                        // record the mesh already carries. It counts toward Covered, so it must be
                        // witnessed here too, or the shortfall would name a type that is fine.
                        if (onCovered is not null)
                            foreach (var check in checks)
                                if (check.Current)
                                    onCovered(check.Entry.NodePath);

                        // An already-current entry never reaches SeedPayloads, so its edges are
                        // written HERE (Doc/Architecture/DependencyGraph → adopted prebuilts): a
                        // build adopted before its bundle carried edges, or whose first edge write
                        // failed, gets its set on the next pass. Only the manifest's JSON is read —
                        // no DLL is decompressed — and the writer's served-MVID guard and
                        // idempotency make it a no-op for a set already stored.
                        var currentEdges = checks
                            .Where(c => c.Current && c.Entry.DependencyEdges is not null)
                            .Select(c => PrebuiltAssemblySeeder.WithAdoptedEdges(
                                mesh, c.Entry.NodePath, c.Entry.DependencyEdges,
                                PrebuiltAssemblySeeder.SeedOutcome.AlreadyServed, logger))
                            .Concat()
                            .IgnoreElements()
                            .Select(_ => default(SeedTally));

                        if (deviating.IsEmpty)
                        {
                            logger?.LogDebug(
                                "ShippedPrebuiltBundles: bundle {Bundle}: all {Current} NodeType(s) "
                                + "already carry this build and the store holds their bytes — no "
                                + "assembly read, no hub activated, no write but their edge sets",
                                Path.GetFileName(bundlePath), alreadyCurrent);
                            return currentEdges.Concat(Observable.Return(new SeedTally(0, alreadyCurrent)));
                        }

                        return currentEdges.Concat(pool
                            // One decompressing read per selected assembly (DLL + PDB): the reader
                            // checks the pool's token before each (review on #7121).
                            .InvokeBlocking(ct => Plugin.Packaging.BundleReader
                                .ReadFile(bundlePath, deviating, ct))
                            .SelectMany(payload => SeedPayloads(
                                mesh, bundlePath, manifest.FrameworkMvid,
                                payload.Assemblies, alreadyCurrent, logger, onCovered,
                                decision, context, ClosureOf(manifest), FileNamesOf(manifest),
                                // The bytes' platform RANGE (policy
                                // platform-backwards-compatibility) — floor and ceiling as the
                                // producer stated them; the seeder declines outside it, loudly.
                                manifest.ProducerPlatformVersion, manifest.PlatformCeiling)));
                    });
                }
            })
            .Catch<SeedTally, Exception>(ex =>
            {
                // 🚨 A pool cancel is not an unreadable bundle (#2480): the pool is draining for
                // teardown, and every later bundle's leaf would be refused the same way. Hand it to
                // SeedBundles, which reports the pass as cancelled ONCE instead of one "could not be
                // read" warning per remaining bundle.
                if (ex is OperationCanceledException)
                    return Observable.Throw<SeedTally>(ex);
                logger?.LogWarning(ex,
                    "ShippedPrebuiltBundles: bundle {Bundle} could not be read — skipped "
                    + "(the sweep compiles instead)", Path.GetFileName(bundlePath));
                return Observable.Return(default(SeedTally) with { Faulted = 1 });
            });

    /// <summary>
    /// Whether this bundle entry is ALREADY on the store under the record the mesh already holds,
    /// so seeding it would change nothing.
    ///
    /// <para>Two witnesses, and both are required. The RECORD
    /// (<see cref="PrebuiltAssemblySeeder.IsAlreadyAdopted"/>, which defers to
    /// <see cref="NodeTypeBakeStatus.Classify"/>) says the last adoption stamped exactly what this
    /// entry would stamp; the STORE says the bytes are still there. Trusting the record alone is
    /// the <see cref="BakeState.BytesMissing"/> trap — a cleared, remounted or partially-restored
    /// assembly volume leaves every record pristine over bytes that are gone, and a skip decided on
    /// it would leave those types permanently unbuilt.</para>
    ///
    /// <para>Fails SAFE: no node, unreadable content, no recorded version, or a store that throws
    /// all answer "not current", so the entry is seeded exactly as it is today.</para>
    /// </summary>
    private static IObservable<bool> IsAlreadyCurrent(
        IAssemblyStore store,
        TypeSnapshot snapshot,
        IMessageHub mesh,
        Plugin.Packaging.BundleReader.AssemblyRef entry,
        ILogger? logger,
        IReadOnlyDictionary<string, string>? dependenciesToStamp = null)
    {
        if (!snapshot.Nodes.TryGetValue(entry.NodePath, out var node))
            return Observable.Return(false);

        // .ContentAs, never a cast: the enumeration crosses hubs, and a NodeTypeDefinition that
        // arrives as an untyped JsonElement (a TypeRegistry without the discriminator) would read
        // as null under `is` and silently re-seed everything.
        var definition = node.ContentAs<NodeTypeDefinition>(mesh.JsonSerializerOptions);
        if (definition is null)
            return Observable.Return(false);

        // 🚨 Probe at LastCompiledVersion, never at node.Version — that is the key the bytes were
        // uploaded under, and the key NodeTypeBakeStatus.ProbeOne will ask about in a moment. (The
        // two differ by design: Seed stamps the version it read BEFORE its own write, and that
        // write bumps the node.) No recorded version means no key to ask about, which Classify
        // already reads as NeverBuilt — resolved here as "not current", so it is seeded.
        if (definition.LastCompiledVersion is not { } version || version < 0)
            return Observable.Return(false);

        return store
            .TryGetAssemblyPath(entry.NodePath, version)
            .Take(1)
            .Select(path => PrebuiltAssemblySeeder.IsAlreadyAdopted(
                definition,
                storeHasBytes: !string.IsNullOrEmpty(path),
                dependenciesToStamp ?? entry.Dependencies,
                liveDependencyIdOf: NodeTypeCompilationHelpers.DependencyIdResolverOf(mesh),
                liveToolchainId: NodeTypeCompilationHelpers.ProcessToolchainId))
            .Catch<bool, Exception>(ex =>
            {
                logger?.LogWarning(ex,
                    "ShippedPrebuiltBundles: assembly store lookup failed for {NodePath} — "
                    + "re-seeding it (an unreadable store must never read as 'already there')",
                    entry.NodePath);
                return Observable.Return(false);
            });
    }

    /// <summary>The simple names of every assembly travelling in the bundle — the module's own
    /// closure, out of the link check's denominator.</summary>
    private static ImmutableHashSet<string> ClosureOf(Plugin.Packaging.BundleReader.Manifest manifest)
    {
        var names = ImmutableHashSet.CreateBuilder<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in manifest.Assemblies ?? [])
            if (!string.IsNullOrEmpty(entry.Assembly))
                names.Add(Path.GetFileNameWithoutExtension(entry.Assembly));
        foreach (var file in manifest.Module?.Assemblies ?? [])
            if (!string.IsNullOrEmpty(file))
                names.Add(Path.GetFileNameWithoutExtension(file));
        return names.ToImmutable();
    }

    /// <summary>Node path → the entry's assembly simple name (for the link report).</summary>
    private static ImmutableDictionary<string, string> FileNamesOf(Plugin.Packaging.BundleReader.Manifest manifest)
        => (manifest.Assemblies ?? [])
            .Where(e => !string.IsNullOrEmpty(e.NodePath) && !string.IsNullOrEmpty(e.Assembly))
            .GroupBy(e => e.NodePath, StringComparer.OrdinalIgnoreCase)
            .ToImmutableDictionary(
                g => g.Key, g => Path.GetFileNameWithoutExtension(g.First().Assembly),
                StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Seed the extracted payloads. Under a tolerant <paramref name="decision"/> each assembly
    /// first proves its platform links against the running process
    /// (<see cref="ModulePlatformLink"/>); one that cannot load here is compiled from source
    /// instead (or refused loudly on a require-prebuilt mesh), never adopted on faith.
    /// </summary>
    private static IObservable<SeedTally> SeedPayloads(
        IMessageHub mesh,
        string bundlePath,
        string? frameworkMvid,
        IReadOnlyList<Plugin.Packaging.BundleReader.Payload> assemblies,
        int alreadyCurrent,
        ILogger? logger,
        Action<string>? onCovered = null,
        AdoptionDecision? decision = null,
        AdoptionContext? context = null,
        ImmutableHashSet<string>? closure = null,
        ImmutableDictionary<string, string>? fileNames = null,
        string? producerPlatformVersion = null,
        string? platformCeiling = null)
        => assemblies
            .Select(a => Observable.Defer(() =>
                {
                    var tolerant = decision?.LinkCheckRequired == true && context is not null;
                    if (tolerant)
                    {
                        var moduleName = fileNames is not null && fileNames.TryGetValue(a.NodePath, out var n)
                            ? n : a.NodePath;
                        var link = ModulePlatformLink.Check(
                            a.Assembly, moduleName, closure ?? ImmutableHashSet<string>.Empty,
                            context!.Surface.Value,
                            PrebuiltAdoptionPolicy.LinkOptionsFor(decision));
                        var verdict = PrebuiltAdoptionPolicy.AfterLink(decision!, link, context.Live);
                        if (verdict.Verdict == AdoptionVerdict.Refuse)
                        {
                            logger?.LogCritical(
                                "ShippedPrebuiltBundles: {NodePath} from {Bundle} REFUSED: {Reason}",
                                a.NodePath, Path.GetFileName(bundlePath), verdict.Reason);
                            return Observable.Return(false);
                        }
                        if (!verdict.Adopts)
                        {
                            logger?.LogInformation(
                                "ShippedPrebuiltBundles: {NodePath} from {Bundle} not adopted: {Reason}",
                                a.NodePath, Path.GetFileName(bundlePath), verdict.Reason);
                            return Observable.Return(false);
                        }
                        logger?.LogInformation(
                            "ShippedPrebuiltBundles: {NodePath} from {Bundle} adopted across identities: {Reason}",
                            a.NodePath, Path.GetFileName(bundlePath), verdict.Reason);
                    }
                    // 🚨 #2813 — a.SourceFingerprint is the producer's statement of which sources
                    // these bytes came from; the owning hub compares it against its own live set
                    // and refuses a provably-stale adoption. Null from a legacy bundle, which still
                    // adopts (as AdoptedUnverified). A tolerant adoption is seeded UNDER THE LIVE
                    // identity with live dependency ids: the policy, not the producer, vouches for
                    // the binding here, and the link check just measured it.
                    return PrebuiltAssemblySeeder
                        .SeedDetailed(mesh, a.NodePath, a.Assembly, a.Pdb,
                            tolerant ? PrebuiltAssemblySeeder.LiveFrameworkMvid : frameworkMvid,
                            logger,
                            tolerant
                                ? PrebuiltAdoptionPolicy.LiveStampOf(a.Dependencies, context!.LiveDependencyIdOf, context.LiveToolchainId)
                                : a.Dependencies,
                            a.SourceFingerprint,
                            // #3583 — the module version these bytes were built at, for the owner's
                            // compatibility rule, as the reader resolved it (#6831): per assembly
                            // when the producer states it, else the manifest's released SemVer.
                            a.ModuleVersion,
                            // #4280 — the paths (and @@-includes) the bytes were built from, for
                            // the owner's arriving-vs-moved distinction.
                            a.SourcePaths,
                            a.SourceIncludes,
                            // A floor crossed on the strength of the measured link check is stamped
                            // with the RUNNING build: the bytes were verified to bind HERE, and the
                            // producer's newer build would make the ladder (OwnedByANewerPlatformBuild)
                            // yield the record to a replica that does not exist.
                            PrebuiltAdoptionPolicy.StampedPlatformVersion(decision, context?.Live.PlatformVersion, producerPlatformVersion),
                            platformCeiling)
                        .Take(1)
                        .Timeout(SeedBudget)
                        // The producer's dependency edges for the build the record now serves
                        // (Doc/Architecture/DependencyGraph → adopted prebuilts). Never changes the verdict.
                        .SelectMany(outcome => PrebuiltAssemblySeeder.WithAdoptedEdges(mesh, a.NodePath, a.DependencyEdges, outcome, logger))
                        .Do(outcome =>
                        {
                            if (outcome is PrebuiltAssemblySeeder.SeedOutcome.DeclinedStaleSources
                                or PrebuiltAssemblySeeder.SeedOutcome.DeclinedStaleSourcesCompileDispatched
                                or PrebuiltAssemblySeeder.SeedOutcome.DeclinedStaleSourcesUnservable)
                                context?.OnDeclined?.Invoke(a.NodePath);
                        })
                        .Select(PrebuiltAssemblySeeder.IsCovered);
                })
                .Do(adopted =>
                {
                    if (adopted)
                        onCovered?.Invoke(a.NodePath);
                })
                .Catch<bool, Exception>(ex =>
                {
                    logger?.LogWarning(ex,
                        "ShippedPrebuiltBundles: seeding {NodePath} from {Bundle} did not "
                        + "complete — the sweep compiles it instead",
                        a.NodePath, Path.GetFileName(bundlePath));
                    return Observable.Return(false);
                }))
            .Concat()
            .Count(adopted => adopted)
            .Select(adopted => new SeedTally(adopted, alreadyCurrent))
            .Do(tally => logger?.LogInformation(
                "ShippedPrebuiltBundles: bundle {Bundle}: adopted {Adopted}/{Deviating} "
                + "prebuilt assembly(ies); {Current} were already current",
                Path.GetFileName(bundlePath), tally.Adopted, assemblies.Count, tally.AlreadyCurrent));
}
