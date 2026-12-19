using System.Collections.Immutable;
using System.IO.Compression;
using System.Reactive.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using MeshWeaver.Compiler;
using MeshWeaver.Hosting;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Plugin.Packaging;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// The OBSERVATION half of <see cref="ReleaseAvailability"/>: reads the published bundle root — the
/// shared storage every bake lane writes to and every portal mounts — and answers, for one target
/// release, "which framework identity is it, and which bundles are sealed under that identity".
///
/// <para>The layout is the publisher's contract, mirrored here exactly once:</para>
/// <code>
/// &lt;root&gt;/_releases/&lt;platform-version&gt;          → a file holding that release's framework identity
/// &lt;root&gt;/_releases/_surface/&lt;platform-version&gt; → THAT release's portal type surface (#3651, exact-release-surface)
/// &lt;root&gt;/&lt;identity&gt;/&lt;source&gt;/&lt;bundle&gt;.zip       → the bundles
/// &lt;root&gt;/&lt;identity&gt;/&lt;source&gt;/platform-surface.json → the bake's surface — descriptive, read by no gate
/// &lt;root&gt;/&lt;identity&gt;/&lt;source&gt;/_complete          → the seal, written strictly LAST
/// </code>
///
/// <para>🚨 <b>The release marker is what makes "the target release's identity" knowable at all.</b>
/// A framework identity is a property of the BINARIES (#1725) — it is resolved by the image, so
/// nothing outside that image can compute it. Rather than guess, the publisher RECORDS it:
/// <c>publish-bake-bundles.sh</c> writes <c>_releases/&lt;version&gt;</c> on every run, keyed by the
/// platform version the self-updater actually compares. No marker therefore means one precise
/// thing — that release published no platform content bake — and the honest answer is
/// <see cref="PackageAvailabilityKind.Indeterminate"/>, i.e. HOLD.</para>
///
/// <para>Sealing is read through <see cref="ShippedPrebuiltBundles.CompletionSentinelFileName"/>
/// with the same rule the boot seeder applies: a source directory counts only when its sentinel is
/// present AND every bundle it lists exists. Anything less is a torn publication that the seeder
/// would skip, so the gate must not count it either — otherwise the gate would clear a release the
/// portal then recompiles.</para>
/// </summary>
public static class PublishedBundleCatalogue
{
    /// <summary>
    /// The directory under the published root holding one marker file per platform release,
    /// named by version, containing that release's framework identity. Leading underscore so it
    /// can never collide with a framework-identity directory (those are <c>s…</c>/<c>g…</c>).
    /// Mirrored in <c>.github/scripts/publish-bake-bundles.sh</c>; the pairing is pinned by
    /// <c>PlatformBakeLaneGuard</c>.
    /// </summary>
    public const string ReleaseMarkerDirectoryName = SealedPublicationIndex.ReleaseMarkerDirectoryName;

    /// <summary>The configuration key naming the published bundle root — forwarded from
    /// <see cref="ShippedPrebuiltBundles.PublishedRootConfigKey"/> so a consumer in the portal
    /// layer can address the same directory without referencing the hosting assembly.</summary>
    public const string PublishedRootConfigKey = ShippedPrebuiltBundles.PublishedRootConfigKey;

    /// <summary>
    /// 🚨 The TARGET platform's type surface, published beside <c>_complete</c> by
    /// <c>publish-bake-bundles.sh</c> (#3651) — forwarded from
    /// <see cref="ModulePlatformSurface.PublishedFileName"/> so the producer (the bake), the
    /// publisher (the script) and this reader name one file. The bake runs INSIDE the target image,
    /// which is the only process that can write what that platform carries; the gate reads it back
    /// to link a landed module against a platform not running anywhere it can reach.
    /// </summary>
    public const string PlatformSurfaceFileName = ModulePlatformSurface.PublishedFileName;

    /// <summary>
    /// 🚨 <b>The EXACT-RELEASE surface (policy <c>exact-release-surface</c>).</b> The subdirectory of
    /// <see cref="ReleaseMarkerDirectoryName"/> holding one file per platform release, named by
    /// version, whose content is the <see cref="PlatformSurfaceFileName"/> document measured on THAT
    /// release's portal image. It is the ONLY surface the gate links a landed module against.
    ///
    /// <para><b>Why not the surface inside the publication.</b> A publication is keyed by content ×
    /// framework identity and one core commit is baked against many portal images whose module
    /// closures differ; the shared <c>_current</c> pointer names whichever bake moved it last, and
    /// two same-source bakes carrying different surfaces cannot be ordered by their source commit —
    /// so the gate judged release X against a surface measured on some OTHER image (the stale
    /// <c>MeshWeaver.AI.ProviderRouting</c> hold of ci.9468, and the backwards race reproduced on
    /// #5818). Keyed by the release, every writer of one key measured the same image and there is
    /// no pointer left to race on.</para>
    ///
    /// <para>A SUBDIRECTORY for the reason <see cref="ReleaseSchemaMarker.DirectoryName"/> is one:
    /// every reader of <see cref="ReleaseMarkerDirectoryName"/> enumerates FILES as version →
    /// identity markers. Mirrored in <c>publish-bake-bundles.sh</c> (<c>RELEASE_SURFACE_DIR</c>)
    /// and carried to the clean version by <c>release.yml</c>.</para>
    /// </summary>
    public const string ReleaseSurfaceDirectoryName = SealedPublicationIndex.ReleaseSurfaceDirectoryName;

    /// <summary>
    /// Reads the catalogue for one target release. Synchronous and total — every failure becomes a
    /// <see cref="ReleaseArtifacts.Unreadable"/> observation rather than an exception, because the
    /// caller's fail-safe answer to "could not read" is already HOLD, and a throw would turn a
    /// hold into a crashed poller.
    /// </summary>
    /// <param name="publishedRoot">The published bundle root
    /// (<see cref="ShippedPrebuiltBundles.PublishedRootConfigKey"/>), or null when this deployment
    /// does not consume CI bakes.</param>
    /// <param name="targetVersion">The platform version being rolled to.</param>
    /// <param name="logger">Diagnostics.</param>
    public static ReleaseObservation Read(string? publishedRoot, string? targetVersion, ILogger? logger = null) =>
        ReadWithRegistryIdentity(publishedRoot, targetVersion, null, logger);

    /// <summary>
    /// <see cref="Read(string?, string?, ILogger?)"/>, for a root that carries no marker for the
    /// target: <paramref name="registryIdentity"/> is the identity the fleet registry records for
    /// that release (<see cref="RegistryReleaseIdentities"/>; policy
    /// <c>release-identity-from-registry</c>) and stands in for the marker ONLY when the marker file
    /// is absent. A marker that exists is read exactly as before and the argument is ignored — the
    /// publisher's file wins. Everything after the identity is known is unchanged: the bundles are
    /// still read from the root, so a registry identity nothing is published under clears nothing.
    /// </summary>
    /// <param name="publishedRoot">The published bundle root.</param>
    /// <param name="targetVersion">The platform version being rolled to.</param>
    /// <param name="registryIdentity">The target's framework identity per the registry, or null
    /// when it was not asked or names none.</param>
    /// <param name="logger">Diagnostics.</param>
    public static ReleaseObservation ReadWithRegistryIdentity(
        string? publishedRoot, string? targetVersion, string? registryIdentity, ILogger? logger = null) =>
        ReadWithLivePublication(publishedRoot, targetVersion, registryIdentity, null, logger);

    /// <summary>
    /// 🚨 <see cref="ReadWithRegistryIdentity"/>, and on a registry-fed root the sealed set is the
    /// LIVE publication's (policy <c>registry-fed-gate-reads-live-publication</c>, MeshWeaver#6622).
    ///
    /// <para>When the registry stood in for an absent marker, the bundles on this root are the
    /// snapshot <c>bundle-fetch</c> pulled when the running pod started — not the publication the
    /// next pod will pull. <paramref name="live"/> is that publication, read from the registry at the
    /// moment the gate runs (<see cref="RegistryLivePublications"/>), and it REPLACES the snapshot's
    /// sealed set: a package counts as sealed exactly when a source's live publication names it. The
    /// snapshot still supplies what only bytes can — dependency records, the sealed module set, the
    /// declared ranges — for the packages it holds. A live reading that could not be made is an
    /// unreadable observation (Indeterminate), never the snapshot as a fall-back: "I could not look"
    /// is not "the snapshot is current".</para>
    ///
    /// <para>Applied only where the registry named the identity (the marker established absent) and
    /// only to a reading of that same identity; a marked release is read exactly as before, and
    /// <paramref name="live"/> is then ignored.</para>
    /// </summary>
    /// <param name="publishedRoot">The published bundle root.</param>
    /// <param name="targetVersion">The platform version being rolled to.</param>
    /// <param name="registryIdentity">The target's framework identity per the registry, or null.</param>
    /// <param name="live">The live publications under that identity, or null when not read.</param>
    /// <param name="logger">Diagnostics.</param>
    public static ReleaseObservation ReadWithLivePublication(
        string? publishedRoot, string? targetVersion, string? registryIdentity,
        LivePublicationReading? live, ILogger? logger = null)
        => ReadCore(publishedRoot, targetVersion, registryIdentity, live, logger, CancellationToken.None);

    /// <summary>
    /// <see cref="Read(string?, string?, ILogger?)"/> from a pooled leaf: the walk of the identity's
    /// publications is one round trip per source, bundle manifest and module bundle, so
    /// <paramref name="cancellationToken"/> (the pool's) is checked before each. A cancel surfaces as
    /// <see cref="OperationCanceledException"/>, never as an unreadable observation: the read did not
    /// fail, the process is stopping. A distinct NAME rather than an overload of <c>Read</c>, so no
    /// bare <c>cref</c> to <c>Read</c> turns ambiguous (CS0419).
    /// </summary>
    /// <param name="publishedRoot">The published bundle root, or null.</param>
    /// <param name="targetVersion">The platform version being rolled to.</param>
    /// <param name="cancellationToken">The pool's token. Required.</param>
    /// <param name="logger">Diagnostics.</param>
    internal static ReleaseObservation ReadObservingToken(
        string? publishedRoot, string? targetVersion, CancellationToken cancellationToken, ILogger? logger = null)
        => ReadCore(publishedRoot, targetVersion, null, null, logger, cancellationToken);

    private static ReleaseObservation ReadCore(
        string? publishedRoot, string? targetVersion, string? registryIdentity,
        LivePublicationReading? live, ILogger? logger, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(targetVersion))
            return new ReleaseObservation(
                new ReleaseTarget(targetVersion, null),
                ReleaseArtifacts.Unreadable("no target release version was given"));

        if (string.IsNullOrWhiteSpace(publishedRoot))
            return new ReleaseObservation(
                new ReleaseTarget(targetVersion, null),
                ReleaseArtifacts.Unreadable(
                    $"no published bundle root is configured ({ShippedPrebuiltBundles.PublishedRootConfigKey})"));

        try
        {
            var markerPath = Path.Combine(publishedRoot, ReleaseMarkerDirectoryName, targetVersion);
            // The identity becomes a directory name under the root, so it is checked HERE, at the
            // filesystem boundary, whoever the caller is: one path segment, outside the root's own
            // underscore namespace. Anything else is treated as not given.
            registryIdentity = registryIdentity?.Trim();
            if (!string.IsNullOrEmpty(registryIdentity) && !RegistryReleaseIdentities.IsIdentity(registryIdentity))
            {
                logger?.LogWarning(
                    "ReleaseAvailability: the registry identity given for release {Version} is not a "
                    + "single path segment — ignored", targetVersion);
                registryIdentity = null;
            }
            // Only an ESTABLISHED absence admits the registry's answer (HasReleaseMarker): a marker
            // whose presence could not be determined falls through to the read below, which reports
            // what it found, and is never overridden.
            var fromRegistry = !string.IsNullOrEmpty(registryIdentity)
                               && HasReleaseMarker(publishedRoot, targetVersion) == false;
            if (fromRegistry)
                logger?.LogInformation(
                    "ReleaseAvailability: release {Version} has no marker under {Root}/{Markers}; its "
                    + "framework identity {Identity} is taken from the registry's release record",
                    targetVersion, publishedRoot, ReleaseMarkerDirectoryName, registryIdentity);
            else if (!File.Exists(markerPath))
            {
                logger?.LogInformation(
                    "ReleaseAvailability: release {Version} has no marker under {Root}/{Markers} — "
                    + "its framework identity is unknown, so no package can be shown adoptable",
                    targetVersion, publishedRoot, ReleaseMarkerDirectoryName);
                return new ReleaseObservation(
                    new ReleaseTarget(targetVersion, null), ReleaseArtifacts.Of([]));
            }

            var identity = fromRegistry ? registryIdentity! : File.ReadAllText(markerPath).Trim();
            if (identity.Length == 0)
                return new ReleaseObservation(
                    new ReleaseTarget(targetVersion, null),
                    ReleaseArtifacts.Unreadable(
                        $"the release marker for {targetVersion} is empty"));

            cancellationToken.ThrowIfCancellationRequested();
            var (surface, surfaceDetail) = ReleaseSurfaceOf(publishedRoot, targetVersion, identity, logger);

            // The live publication applies only to the identity the registry named, read from it.
            var liveHere = fromRegistry && live is not null
                ? string.Equals(live.Identity, identity, StringComparison.Ordinal) ? live : null
                : null;

            if (!Directory.Exists(Path.Combine(publishedRoot, identity)))
            {
                if (liveHere is null)
                    logger?.LogInformation(
                        "ReleaseAvailability: release {Version} resolves framework identity {Identity}, "
                        + "but nothing is published under it — every package would be recompiled",
                        targetVersion, identity);
                return new ReleaseObservation(
                    new ReleaseTarget(targetVersion, identity),
                    Live(ReleaseArtifacts.Of([]), liveHere, targetVersion, logger)
                        with { PlatformSurface = surface, PlatformSurfaceDetail = surfaceDetail });
            }

            return new ReleaseObservation(
                new ReleaseTarget(targetVersion, identity),
                Live(ArtifactsForIdentityObservingToken(Path.Combine(publishedRoot, identity), logger, cancellationToken), liveHere, targetVersion, logger)
                    with { PlatformSurface = surface, PlatformSurfaceDetail = surfaceDetail });
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            // Fail SAFE and NAMED: an IO fault against the share is an availability incident, and
            // the caller must be able to tell it apart from an incompatible release.
            logger?.LogWarning(ex,
                "ReleaseAvailability: could not read the published bundle root {Root} for release "
                + "{Version}", publishedRoot, targetVersion);
            return new ReleaseObservation(
                new ReleaseTarget(targetVersion, null),
                ReleaseArtifacts.Unreadable(ex.Message));
        }
    }

    /// <summary>
    /// The snapshot's artifacts with the sealed set taken from the live publication — or, when the
    /// live reading could not be made, an unreadable observation naming why. Unchanged when no live
    /// reading applies.
    /// </summary>
    private static ReleaseArtifacts Live(
        ReleaseArtifacts snapshot, LivePublicationReading? live, string targetVersion, ILogger? logger)
    {
        if (live is null)
            return snapshot;
        if (live.Refusal is { } refusal)
        {
            logger?.LogWarning(
                "ReleaseAvailability: release {Version}'s live publications under {Identity} could not be "
                + "read ({Refusal}) — no package is counted from this pod's snapshot instead",
                targetVersion, live.Identity, refusal);
            return snapshot with
            {
                SealedBundles = ReleaseArtifacts.Of([]).SealedBundles,
                ReadFailure = $"the live registry publications under framework identity {live.Identity} "
                              + $"could not be read ({refusal}); this root's bundles are the snapshot the "
                              + "running pod pulled at start, not the publication the next pod will pull",
            };
        }
        var sealedLive = ReleaseArtifacts.Of(live.Packages).SealedBundles;
        var withdrawn = snapshot.SealedBundles.Except(sealedLive);
        var added = sealedLive.Except(snapshot.SealedBundles);
        logger?.LogInformation(
            "ReleaseAvailability: release {Version} is judged against the LIVE registry publications "
            + "under {Identity} ({Published} of {Sources} source(s) published, {Count} package(s)); "
            + "this pod's snapshot differs by {Withdrawn} withdrawn [{WithdrawnNames}] and {Added} added [{AddedNames}]",
            targetVersion, live.Identity, live.Sources.Count(s => s.IndexDigest is not null), live.Sources.Length,
            sealedLive.Count, withdrawn.Count, string.Join(", ", withdrawn.Order(StringComparer.Ordinal)),
            added.Count, string.Join(", ", added.Order(StringComparer.Ordinal)));
        return snapshot with { SealedBundles = sealedLive };
    }

    /// <summary>
    /// The SOURCES this root materialises — every <c>&lt;root&gt;/&lt;identity&gt;/&lt;source&gt;</c>
    /// directory name, across every identity directory, distinct case-insensitively. On a root
    /// <c>bundle-fetch</c> fills these are the chart's <c>bundles.sources</c> that held a
    /// publication when the pod started; the gate reads each one's live publication
    /// (<see cref="RegistryLivePublications"/>). Underscore-prefixed entries (the marker directory, a
    /// staging directory) are not sources. Throws on an enumeration fault — the caller's I/O pool
    /// turns it into a named refusal.
    /// </summary>
    /// <param name="publishedRoot">The published bundle root.</param>
    public static ImmutableArray<string> SourcesOnRoot(string? publishedRoot)
    {
        if (string.IsNullOrWhiteSpace(publishedRoot) || !Directory.Exists(publishedRoot))
            return [];
        return
        [
            .. Directory.EnumerateDirectories(publishedRoot)
                .Where(d => !Path.GetFileName(d).StartsWith('_'))
                .SelectMany(Directory.EnumerateDirectories)
                .Select(Path.GetFileName)
                .Where(name => !string.IsNullOrWhiteSpace(name) && !name.StartsWith('_'))
                .Select(name => name!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.Ordinal),
        ];
    }

    /// <summary>
    /// Whether the publisher's marker for <paramref name="targetVersion"/> is on this root — the
    /// question that decides whether the registry may stand in for it. Three answers, because
    /// "absent" and "could not tell" decide opposite things: <c>true</c> present, <c>false</c>
    /// established ABSENT (the file or its directory does not exist), <c>null</c> undetermined
    /// (access denied, an I/O fault, no root or version). Only an established absence admits the
    /// registry's answer; an undetermined marker is never treated as a missing one, so a marker
    /// that could not be read is never overridden.
    /// </summary>
    /// <param name="publishedRoot">The published bundle root.</param>
    /// <param name="targetVersion">The platform version being rolled to.</param>
    public static bool? HasReleaseMarker(string? publishedRoot, string? targetVersion)
    {
        if (string.IsNullOrWhiteSpace(publishedRoot) || string.IsNullOrWhiteSpace(targetVersion))
            return null;
        try
        {
            // GetAttributes, not File.Exists: Exists answers false for access-denied and for most
            // I/O failures, which would report an unreadable marker as an absent one.
            var attributes = File.GetAttributes(
                Path.Combine(publishedRoot, ReleaseMarkerDirectoryName, targetVersion));
            return (attributes & FileAttributes.Directory) == 0 ? true : null;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Reactive form — the file-system leaf runs on the caller's I/O pool, never on a hub
    /// action block.</summary>
    public static IObservable<ReleaseObservation> Observe(
        IIoPool pool, string? publishedRoot, string? targetVersion, ILogger? logger = null) =>
        pool.InvokeBlocking(ct => ReadObservingToken(publishedRoot, targetVersion, ct, logger));

    /// <summary>
    /// Every bundle sealed under one framework-identity directory, across all producing sources —
    /// bundle IDS, extension stripped, case-insensitive. Same completeness contract as the boot
    /// seeder: sentinel present, every listed bundle on disk, else the whole source contributes
    /// nothing (the seeder would skip it, so a gate that counted it would clear a release the
    /// portal then recompiles).
    ///
    /// <para>🚨 <b>This was the deployment gate's denominator, and it must never be that again
    /// (#3441).</b> Asked of the RUNNING identity to decide which installed packages are
    /// content-bearing, it made the expected set a function of the artifact store the gate was
    /// about to judge: a package whose bake broke left the set and every later roll was green
    /// about it. The gate now reads
    /// <see cref="EverSealedBundles(string?, ILogger?)"/> instead. This overload answers the
    /// narrower factual question — <i>what is sealed under THIS one identity</i> — which remains a
    /// legitimate reading (it is what the boot seeder effectively resolves, and what
    /// <c>ReleaseGateDenominatorTest</c> uses to reproduce the old verdict as its negative
    /// control). It has no production caller today; kept public deliberately rather than deleted,
    /// because a public surface here can have in-mesh and satellite callers the compiler cannot
    /// see.</para>
    /// </summary>
    public static ImmutableHashSet<string> SealedBundlesForIdentity(
        string? publishedRoot, string? identity, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(publishedRoot) || string.IsNullOrWhiteSpace(identity))
            return ReleaseArtifacts.Of([]).SealedBundles;
        var identityDirectory = Path.Combine(publishedRoot, identity);
        if (!Directory.Exists(identityDirectory))
            return ReleaseArtifacts.Of([]).SealedBundles;
        return ReleaseArtifacts.Of(SealedBundleNames(identityDirectory, logger)).SealedBundles;
    }

    /// <summary>
    /// 🚨 <b>The deployment gate's DENOMINATOR, and it must not come from the artifact under
    /// judgement (#3441).</b> Every bundle id this root has EVER sealed, across every framework
    /// identity it holds — plus how many identities actually carried a sealed publication, so a
    /// caller can tell "this root serves no bakes" from "this root serves bakes and this package
    /// is not among them".
    ///
    /// <para><b>Why not simply ask the LIVE identity.</b> That is what the gate used to do, and it
    /// is the vacuous-denominator shape this repo forbids elsewhere: a package counted as
    /// content-bearing exactly when it had a sealed bundle under the identity running NOW, read
    /// from the same store the gate was about to judge. So a package whose bake BROKE silently
    /// left the denominator and every later roll was green about it — the gate stopped asking
    /// about precisely the package that had stopped being baked. In the limit, an identity with no
    /// publication at all made every installed package non-content-bearing and the content half of
    /// the gate checked NOTHING while reporting a pass, which is "0 expected, 0 found, green".
    /// That is the state the maintainer named: <i>"we kept rolling without edu being properly
    /// baked"</i>.</para>
    ///
    /// <para><b>Why this is independent.</b> The judgement is about the TARGET release's identity
    /// directory; the denominator is read from the OTHER identity directories — publications made
    /// by earlier CD waves, which the run under judgement cannot have written. And it is MONOTONE:
    /// a package that has once shipped a bake can never silently leave the denominator, so a bake
    /// that regresses to nothing is a HOLD rather than an exemption.</para>
    ///
    /// <para><b>Why it still cannot freeze an environment.</b> A package that has never sealed a
    /// bundle under any identity — a module-only or NodeType-less package, which produces no
    /// bundle ever — is still not demanded, exactly as before. The exemption is preserved; only
    /// its EVIDENCE moved from "one identity's answer today" to "any identity's answer ever".</para>
    ///
    /// <para>🚨 <b>The cost of monotone, stated honestly.</b> A package that legitimately STOPS
    /// shipping content — its last NodeType removed while it stays installed — produces no bundle
    /// for the target identity and will hold, and keep holding; uninstalling it clears the hold
    /// (the outer set is the environment's install records), re-baking does not. That is a
    /// deliberate trade against the erosion bug, and the direction is chosen: the old failure was
    /// SILENT (rolling onto content that was not there), this one is LOUD — named on the policy
    /// node and re-evaluated every tick. A gate that is visibly wrong can be acted on; one that is
    /// invisibly wrong cannot.</para>
    ///
    /// <para>🚨 <b>It reads each source's sentinel DECLARATION, not a per-bundle presence check</b>
    /// (<see cref="DeclaredBundlesOf"/>). That is deliberate in both directions: inclusive, because
    /// a torn publication that once listed a package should keep that package in the set the gate
    /// asks about (which can only HOLD, never exempt); and cheap, because this reads EVERY identity
    /// on a network share against a 60 s verdict budget, and a denominator expensive enough to time
    /// out would answer <see cref="PackageAvailabilityKind.Indeterminate"/> and freeze every
    /// environment. The full presence check stays exactly where it decides the verdict —
    /// <see cref="ArtifactsForIdentity"/>, on the target identity.</para>
    /// </summary>
    /// <summary>
    /// 🚨 <b>Every platform release this root has a marker for — the roll SELECTOR's candidate
    /// universe (#3479).</b> Unordered; the caller applies its own SemVer ordering and policy
    /// filters (<c>VersionSelect</c>), because this assembly holds no opinion about which release
    /// is newer.
    ///
    /// <para><b>Why the markers are the right universe.</b> A release's framework identity is a
    /// property of its BINARIES and cannot be computed from a tag, so <c>_releases/&lt;version&gt;</c>
    /// is the only way anything outside the image learns it. A version with no marker therefore has
    /// no resolvable identity, every package answers
    /// <see cref="PackageAvailabilityKind.Indeterminate"/> for it, and it could never be SELECTED —
    /// so enumerating the markers loses no candidate the selector could have chosen, and it lets an
    /// environment answer "which release should I be on" without listing a container registry it
    /// may not be able to reach.</para>
    ///
    /// <para>Fail-safe and NAMED, like every other read here: an absent or unreadable root returns
    /// a <see cref="PublishedReleaseCatalogue.Refusal"/> rather than an empty list, because "no
    /// releases published" and "I could not look" decide opposite things.</para>
    /// </summary>
    public static PublishedReleaseCatalogue PublishedReleases(
        string? publishedRoot, ILogger? logger = null)
        => PublishedReleasesObservingToken(publishedRoot, CancellationToken.None, logger);

    /// <summary>
    /// <see cref="PublishedReleases(string?, ILogger?)"/> from a pooled leaf: the marker listing is
    /// materialised entry by entry, checking <paramref name="cancellationToken"/> (the pool's) before
    /// each and before the sort. A cancel surfaces as <see cref="OperationCanceledException"/>, never
    /// as an unreadable catalogue.
    /// </summary>
    /// <param name="publishedRoot">The published bundle root.</param>
    /// <param name="cancellationToken">The pool's token. Required.</param>
    /// <param name="logger">Diagnostics.</param>
    internal static PublishedReleaseCatalogue PublishedReleasesObservingToken(
        string? publishedRoot, CancellationToken cancellationToken, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(publishedRoot))
            return PublishedReleaseCatalogue.Unreadable(
                $"no published bundle root is configured ({ShippedPrebuiltBundles.PublishedRootConfigKey})");

        var markers = Path.Combine(publishedRoot, ReleaseMarkerDirectoryName);
        if (!Directory.Exists(markers))
            return PublishedReleaseCatalogue.Unreadable(
                $"the published bundle root '{publishedRoot}' holds no '{ReleaseMarkerDirectoryName}' "
                + "directory, so no release's framework identity is knowable here — cannot determine "
                + "which releases exist here, so none is selected from this root");

        try
        {
            return new PublishedReleaseCatalogue(
                [.. Directory.EnumerateFiles(markers)
                    .Select(path =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        return Path.GetFileName(path);
                    })
                    .ToList()
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Select(name => name!)
                    .OrderBy(name => name, StringComparer.Ordinal)],
                null);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            logger?.LogWarning(ex,
                "ReleaseAvailability: could not list the published releases under {Root}/{Markers}",
                publishedRoot, ReleaseMarkerDirectoryName);
            return PublishedReleaseCatalogue.Unreadable(
                $"the release markers under '{markers}' could not be listed ({ex.Message})");
        }
    }

    /// <summary>Reactive form of <see cref="PublishedReleases(string?, ILogger?)"/> — the
    /// file-system leaf runs on the caller's I/O pool, never on a hub action block.</summary>
    public static IObservable<PublishedReleaseCatalogue> ObserveReleases(
        IIoPool pool, string? publishedRoot, ILogger? logger = null) =>
        pool.InvokeBlocking(ct => PublishedReleasesObservingToken(publishedRoot, ct, logger));

    public static SealedBundleFloor EverSealedBundles(string? publishedRoot, ILogger? logger = null)
    {
        if (RootRefusal(publishedRoot) is { } rootRefusal)
            return SealedBundleFloor.Unreadable(rootRefusal);

        var bundles = new List<string>();
        var identities = 0;
        try
        {
            foreach (var identityDirectory in Directory.EnumerateDirectories(publishedRoot!)
                         .OrderBy(d => d, StringComparer.Ordinal))
            {
                if (IsReleaseMarkerDirectory(identityDirectory))
                    continue;
                var declaration = DeclaredBundlesUnderIdentity(identityDirectory, logger);
                if (declaration.Refusal is not null)
                    return SealedBundleFloor.Unreadable(declaration.Refusal);
                if (declaration.Declared.Count == 0)
                    continue;
                identities++;
                bundles.AddRange(declaration.Declared);
            }
        }
        catch (Exception ex)
        {
            // An IO fault against the share is an availability incident, and it must be
            // distinguishable from an empty root for exactly the reason above.
            logger?.LogWarning(ex,
                "ReleaseAvailability: could not read the published bundle root {Root} while "
                + "establishing which packages must carry a sealed bake", publishedRoot);
            return SealedBundleFloor.Unreadable(
                $"the published bundle root '{publishedRoot}' could not be read ({ex.Message})");
        }
        return new SealedBundleFloor(ReleaseArtifacts.Of(bundles).SealedBundles, identities);
    }

    /// <summary>
    /// Why the published root itself cannot be read, or null when it can.
    ///
    /// <para>🚨 "I could not look" is NOT "there is nothing here", and the difference decides the
    /// verdict: an unreadable root must HOLD (Indeterminate), while a readable root that holds no
    /// publication is the one stated applicability exemption. A configured root that does not EXIST
    /// is the mis-mount / mistyped-path case — the deployment declares it consumes CI bakes and its
    /// storage is not there — so it is a refusal, never an exemption. Collapsing the two is the same
    /// vacuity <see cref="EverSealedBundles"/> exists to remove. Shared with
    /// <see cref="SealedBundleFloorCache"/> so the cached reading and the full walk cannot drift
    /// about what an absent root means.</para>
    /// </summary>
    internal static string? RootRefusal(string? publishedRoot) =>
        string.IsNullOrWhiteSpace(publishedRoot)
            ? $"no published bundle root is configured ({ShippedPrebuiltBundles.PublishedRootConfigKey})"
            : !Directory.Exists(publishedRoot)
                ? $"the configured published bundle root '{publishedRoot}' does not exist — this "
                  + "deployment declares that it consumes CI bakes, so an absent root is an "
                  + "unreadable one (a volume that did not mount, or a mistyped path), not evidence "
                  + "that nothing is published. Cannot determine ≠ clear to proceed."
                : null;

    /// <summary>
    /// The release-marker directory holds version→identity FILES, never a publication. Skipping it
    /// by name keeps "how many identities published" honest — it would contribute no bundles either
    /// way, but it would not be an identity.
    /// </summary>
    internal static bool IsReleaseMarkerDirectory(string directory) =>
        string.Equals(Path.GetFileName(directory), ReleaseMarkerDirectoryName, StringComparison.Ordinal);

    /// <summary>
    /// What ONE framework-identity directory declares — the per-identity leaf of
    /// <see cref="EverSealedBundles"/>, factored out so <see cref="SealedBundleFloorCache"/> can call
    /// exactly this code for the identities it has not read before. Never throws for a per-source
    /// condition it has an answer for; an enumeration fault is left to the caller's own catch, which
    /// is what turns it into a named refusal over the whole root.
    /// </summary>
    /// <param name="identityDirectory">A <c>&lt;root&gt;/&lt;identity&gt;</c> directory.</param>
    /// <param name="logger">Diagnostics.</param>
    internal static IdentityDeclaration DeclaredBundlesUnderIdentity(
        string identityDirectory, ILogger? logger)
    {
        var declaredHere = new List<string>();
        foreach (var sourceDirectory in Directory.EnumerateDirectories(identityDirectory)
                     .OrderBy(d => d, StringComparer.Ordinal))
        {
            var declaration = DeclaredBundlesOfSource(sourceDirectory, logger);
            if (declaration.Refusal is not null)
                return new IdentityDeclaration([], declaration.Refusal);
            if (declaration.Declared is not null)
                declaredHere.AddRange(declaration.Declared);
        }
        return new IdentityDeclaration(declaredHere, null);
    }

    /// <summary>
    /// What ONE source directory under one framework identity declares — the leaf of the
    /// denominator, and the unit <see cref="SealedBundleFloorCache"/> remembers, because a source
    /// directory is the smallest thing a publisher writes as a whole.
    ///
    /// <para>The sentinel's DECLARATION, not a per-bundle presence check — see
    /// <see cref="DeclaredBundlesOf"/> for why the denominator must be both inclusive and cheap.</para>
    /// </summary>
    /// <param name="sourceDirectory">A <c>&lt;root&gt;/&lt;identity&gt;/&lt;source&gt;</c> directory.</param>
    /// <param name="logger">Diagnostics.</param>
    internal static SourceDeclaration DeclaredBundlesOfSource(string sourceDirectory, ILogger? logger) =>
        DeclaredBundlesOfSource(sourceDirectory, logger, CancellationToken.None);

    /// <summary>Reads one source's declaration under its owning worker's cancellation.</summary>
    /// <param name="sourceDirectory">The source publication directory.</param>
    /// <param name="logger">Diagnostics.</param>
    /// <param name="cancellationToken">Cancellation of the filesystem worker.</param>
    internal static SourceDeclaration DeclaredBundlesOfSource(
        string sourceDirectory, ILogger? logger, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // 🚨 A POINTER THAT CANNOT BE FOLLOWED SHRINKS THIS DENOMINATOR, and a smaller
        // denominator is the one direction that EXEMPTS a package from the gate (#3461
        // phase 5). Until the flat compatibility copy was disposed of, the fall-back landed
        // on a sealed copy and this read what that source declares; now it lands on a
        // source directory holding nothing, so the source silently declares NOTHING. The
        // floor is the set of packages that must carry a sealed bake, so reading it short
        // clears a release that should hold — cannot determine ≠ clear to proceed.
        var pointer = ShippedPrebuiltBundles.ResolvePublicationPointer(sourceDirectory, cancellationToken, logger);
        cancellationToken.ThrowIfCancellationRequested();
        var declared = DeclaredBundlesOf(pointer.Directory);
        cancellationToken.ThrowIfCancellationRequested();
        if (declared is null && pointer.Fault is not null)
            return new SourceDeclaration(
                null,
                $"the publication pointer of '{sourceDirectory}' could not be followed "
                + $"({pointer.Fault}) and no sealed publication sits behind it, so what that "
                + "source declares could not be read — the floor would be SMALLER than what "
                + "is published, which exempts a package instead of holding it (#3461)");
        return new SourceDeclaration(declared, null);
    }

    /// <summary>
    /// 🚨 The FULL observation of one identity (#3175): the sealed bundle ids, the module set every
    /// complete source sealed (each module bundle read for the MVID of every <c>MeshWeaver.*</c>
    /// assembly it CARRIES, spelt as the dependency records spell it), and every sealed bundle's
    /// per-NodeType dependency record. The bytes were always on disk — <see cref="SealedModulesOf"/>
    /// already refused a torn set — and <see cref="ReleaseAvailability"/> can only assert CONSISTENCY
    /// when it is handed both halves. Reads every bundle's MANIFEST, and for each sealed module bundle
    /// inflates its module-folder assemblies into memory to read the MVID from their PE metadata —
    /// never a content bundle's NodeType assembly bytes.
    /// </summary>
    /// <remarks>
    /// <para>A module bundle that cannot be read, or a source sealed before module sealing existed,
    /// becomes the set's <see cref="SealedModuleSet.Refusal"/> — a named unreadability the gate turns
    /// into a HOLD — and never a silent omission that would read as "no module here".</para>
    ///
    /// <para>🚨 <b>Every COPY is accounted for, not only the declared one (#3221).</b> A module-owned
    /// <c>MeshWeaver.*</c> sibling RIDES the bundles that reference it
    /// (<see href="../ModuleClosureAccounting">Module Closure Accounting</see>), so one assembly name
    /// reaches a mesh from several bundles at once: measured on MeshWeaver.Plugins <c>main</c>
    /// 2026-09-03, 19 of 37 module bundles carry a copy of an assembly some OTHER package declares as
    /// its module — <c>MeshWeaver.Markdown.Collaboration</c> (Essentials') rides 14 of them and
    /// <c>MeshWeaver.AI</c> (AI's) rides 12. Those copies must be the SAME BUILD: the loader collapses
    /// them to whichever loads first, so a divergence makes the live MVID a coin toss and every
    /// NodeType binding the name is declined at adoption. Riding copies therefore take part in
    /// <see cref="SealedModuleSet.Conflicts"/>, while only the DECLARED entry defines
    /// <see cref="SealedModuleSet.MvidByModule"/> — the entry is what an instance registers as an
    /// <c>InstalledModuleAssembly</c> and therefore what <c>NodeTypeCompilationHelpers.ModuleMvidsOf</c>
    /// reports, so a ride-only name must not start standing in for a module nothing declares.</para>
    /// </remarks>
    internal static ReleaseArtifacts ArtifactsForIdentity(string identityDirectory, ILogger? logger)
        => ArtifactsForIdentityObservingToken(identityDirectory, logger, CancellationToken.None);

    /// <summary><see cref="ArtifactsForIdentity"/>, checking
    /// <paramref name="cancellationToken"/> before every source, bundle manifest and module bundle
    /// it reads.</summary>
    internal static ReleaseArtifacts ArtifactsForIdentityObservingToken(
        string identityDirectory, ILogger? logger, CancellationToken cancellationToken)
    {
        var bundles = new List<string>();
        var records = ImmutableArray.CreateBuilder<BundleDependencyRecord>();
        var ranges = ImmutableDictionary.CreateBuilder<string, BundlePlatformRange>(StringComparer.OrdinalIgnoreCase);
        // The DECLARED modules — what an instance registers, and therefore what a record must name.
        var sealedBy = new Dictionary<string, (string Mvid, string Source)>(StringComparer.Ordinal);
        // …and the bundle that declared each — the bytes boot adopts for it at the roll.
        var declaredIn = new Dictionary<string, string>(StringComparer.Ordinal);
        // EVERY copy of every MeshWeaver.* assembly the sealed module bundles carry, declared or
        // riding: the first one seen per name, against which every later copy must compare equal.
        var producedBy = new Dictionary<string, SealedCopy>(StringComparer.Ordinal);
        var conflicts = ImmutableArray.CreateBuilder<string>();
        var refusals = new List<string>();
        // Every readable module bundle of every complete source, judged only once all are read, so a
        // newer bundle in a LATER source can still supersede an older one read first (#7936).
        var observed = new List<ObservedModuleBundle>();
        // 🚨 No platform surface is read here (policy exact-release-surface): the surface belongs
        // to a RELEASE, not to an identity's publications, and Read attaches the one recorded for
        // the release being judged. The meshweaver-content-first order is kept for the module
        // conflict attribution below, which names the first source that sealed a copy.
        // The listing is a step boundary too (review on #7121): checked before it starts, and per entry
        // as the sort drains it — the Select runs once per yielded directory, BEFORE ordering.
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var sourceDirectory in Directory.EnumerateDirectories(identityDirectory)
                     .Select(d =>
                     {
                         cancellationToken.ThrowIfCancellationRequested();
                         return d;
                     })
                     .OrderBy(d => string.Equals(Path.GetFileName(d), "meshweaver-content", StringComparison.Ordinal) ? 0 : 1)
                     .ThenBy(d => d, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // 🚨 #3461: `publication` is where the bytes ARE (the pointed-to generation, or the
            // source directory in the flat layout); `sourceDirectory` only names the SOURCE.
            var (publication, complete) = CompletePublicationOf(sourceDirectory, logger, cancellationToken);
            if (complete is null)
                continue;
            var source = Path.GetFileName(sourceDirectory)!;
            bundles.AddRange(complete);
            foreach (var bundle in complete)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (bundleRecords, range) = ManifestFactsOf(Path.Combine(publication, bundle), bundle, logger);
                records.AddRange(bundleRecords);
                if (range is not null)
                    ranges[StripZip(bundle)] = range;
            }
            var modules = ReadModuleSetObservingToken(sourceDirectory, logger, null, cancellationToken);
            if (modules.Modules is null)
            {
                refusals.Add($"source '{source}': {modules.Refusal}");
                continue;
            }
            foreach (var moduleBundle in modules.Modules)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = Path.Combine(
                    modules.Directory ?? publication, ModulesDirectoryName, moduleBundle);
                ImmutableArray<SealedModuleAssembly> carried;
                string? version;
                try
                {
                    carried = SealedModuleAssembliesOf(path, cancellationToken);
                    version = PluginBundleClient.DeclaredModuleVersion(BundleReader.ReadManifest(path));
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or BadImageFormatException or InvalidOperationException)
                {
                    refusals.Add($"source '{source}': module bundle '{moduleBundle}' is unreadable — {ex.Message}");
                    continue;
                }
                observed.Add(new ObservedModuleBundle(source, moduleBundle, path, version, carried));
            }
        }

        // 🚨 A MOVED package's old module bundle is not a second producer (MeshWeaver.Plugins#7936).
        // A package that moved between repositories leaves its old source's sealed publication
        // behind, so its module reaches this identity twice: the new source's bundle at the current
        // version and the old one at the version it had when it moved. Before this rule the two
        // DIFFERENT builds were a `module X:` conflict, and every package binding X was held as
        // SealedSetInconsistent until someone retired the old publication. The bundle whose declared
        // module another bundle declares at a STRICTLY newer version is left out whole — its riding
        // copies too, since they were built in the same wave — exactly the rule the prebuilt seeding
        // pass applies to NodeType entries (ShippedPrebuiltBundles.SupersededEntries, #7878). Equal or
        // unknown versions decide nothing: both bundles stay, and a divergence stays a conflict.
        var superseded = SupersededModuleBundles(observed);
        foreach (var bundle in observed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (superseded.TryGetValue(bundle, out var newer))
            {
                logger?.LogInformation(
                    "ReleaseAvailability: module bundle '{Bundle}' of source '{Source}' declares {Module} at "
                    + "{Version}, superseded by '{NewerBundle}' of source '{NewerSource}' at {NewerVersion} — "
                    + "left out of the sealed module set",
                    bundle.Bundle, bundle.Source, bundle.Carried[0].Name, bundle.Version,
                    newer.Bundle, newer.Source, newer.Version);
                continue;
            }
            var (source, moduleBundle, path) = (bundle.Source, bundle.Bundle, bundle.Path);
            {
                foreach (var (name, mvid, isEntry) in bundle.Carried)
                {
                    if (producedBy.TryGetValue(name, out var first))
                    {
                        if (!string.Equals(first.Mvid, mvid, StringComparison.Ordinal))
                            conflicts.Add(
                                $"module {name}: source '{first.Source}' sealed {first.Mvid} "
                                + $"{RoleOf(first.IsEntry)} '{first.Bundle}', source '{source}' sealed "
                                + $"{mvid} {RoleOf(isEntry)} '{moduleBundle}'");
                    }
                    else
                    {
                        producedBy[name] = new SealedCopy(mvid, source, moduleBundle, isEntry);
                    }
                    if (isEntry && sealedBy.TryAdd(name, (mvid, source)))
                        declaredIn[name] = path;
                }
            }
        }

        var conflicted = conflicts.Select(c => c[..c.IndexOf(':')]["module ".Length..]).ToHashSet(StringComparer.Ordinal);
        return new ReleaseArtifacts(ReleaseArtifacts.Of(bundles).SealedBundles)
        {
            Modules = new SealedModuleSet(
                sealedBy.Where(kv => !conflicted.Contains(kv.Key))
                    .ToImmutableDictionary(kv => kv.Key, kv => kv.Value.Mvid, StringComparer.Ordinal),
                conflicts.ToImmutable(),
                refusals.Count == 0 ? null : string.Join("; ", refusals))
            {
                BundlePathByModule = declaredIn.Where(kv => !conflicted.Contains(kv.Key))
                    .ToImmutableDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal),
            },
            DependencyRecords = records.ToImmutable(),
            BundleRanges = ranges.ToImmutable(),
        };
    }

    /// <summary>
    /// The surface recorded for EXACTLY <paramref name="version"/> —
    /// <c>&lt;root&gt;/_releases/_surface/&lt;version&gt;</c> — parsed, or the reason it yields none.
    /// Never a fallback to another release's surface or to a publication's: a release with no
    /// surface of its own is UNMEASURED (every link check Indeterminate — reported, neither a hold
    /// nor clearance), because a surface measured on a different image is exactly the wrong answer
    /// this read exists to retire (policy <c>exact-release-surface</c>).
    /// </summary>
    internal static (ModulePlatformSurface? Surface, string? Note) ReleaseSurfaceOf(
        string publishedRoot, string version, string identity, ILogger? logger)
    {
        var relative = $"{ReleaseMarkerDirectoryName}/{ReleaseSurfaceDirectoryName}/{version}";
        var path = Path.Combine(publishedRoot, ReleaseMarkerDirectoryName, ReleaseSurfaceDirectoryName, version);
        if (!File.Exists(path))
            return (null,
                $"release {version} records no {PlatformSurfaceFileName} of its own ({relative} is absent — "
                + "the release predates exact-release surfaces, or its bake carried none), so its type "
                + "surface is unknown here; no other release's or publication's surface stands in for it");
        ModulePlatformSurface surface;
        try
        {
            surface = ModulePlatformSurface.FromJson(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger?.LogWarning(ex,
                "ReleaseAvailability: {Path} is present but unusable — release {Version}'s type surface "
                + "cannot be read from it, so no landed module can be linked against this release",
                path, version);
            return (null, $"release {version}: {relative} ({PlatformSurfaceFileName}) could not be read ({ex.Message})");
        }
        // The document names the identity it was measured under. A surface of another identity is
        // not this release's, whatever its file name says — reported, never linked against.
        if (!string.IsNullOrWhiteSpace(surface.Identity)
            && !string.Equals(surface.Identity, identity, StringComparison.Ordinal))
        {
            logger?.LogWarning(
                "ReleaseAvailability: {Path} describes framework identity {SurfaceIdentity}, but release "
                + "{Version} resolves {Identity} — not linking against a surface of another platform",
                path, surface.Identity, version, identity);
            return (null,
                $"release {version}: {relative} describes framework identity '{surface.Identity}', but the "
                + $"release marker names '{identity}' — a surface of another platform is not linked against");
        }
        return (surface, null);
    }

    /// <summary>
    /// Every <c>MeshWeaver.*</c> assembly a sealed module bundle CARRIES — its declared entry first,
    /// then each riding sibling — with each MVID in the dependency-record spelling
    /// (<c>mvid:&lt;N&gt;</c> — <c>NodeTypeCompilationHelpers.ModuleMvidsOf</c>'s projection, so the
    /// gate compares the id the seeder will compute). The entry is the manifest's
    /// <c>module.assemblyName</c>, else the single assembly under the module folder — the same
    /// resolution the lanes apply when they compose the bundle.
    ///
    /// <para>🚨 <b>What is read, and why that set (#3221).</b> The module folder is FLAT and holds
    /// the module's private closure, so it carries the entry plus whatever rode with it. Only
    /// <c>MeshWeaver.*</c> names are folded in: those bind by a strictly synchronised
    /// <c>AssemblyVersion</c>, so two copies under one simple name are one assembly identity and the
    /// loader keeps whichever it saw first — that is the double-production hazard. A third-party
    /// diamond RIDES by design, versions independently, and is deliberately NOT judged here. The
    /// files are read from the ARCHIVE rather than from <c>module.assemblies</c>, because what lands
    /// is what the bundle contains, not what its manifest claims.</para>
    /// </summary>
    internal static ImmutableArray<SealedModuleAssembly> SealedModuleAssembliesOf(string moduleBundlePath)
        => SealedModuleAssembliesOf(moduleBundlePath, CancellationToken.None);

    /// <summary><see cref="SealedModuleAssembliesOf(string)"/> from a pooled leaf: each assembly is
    /// inflated into memory to read its MVID, so <paramref name="cancellationToken"/> is checked before
    /// the bundle is opened and before EACH assembly's extraction — a drain during the first one stops
    /// before the next.</summary>
    internal static ImmutableArray<SealedModuleAssembly> SealedModuleAssembliesOf(
        string moduleBundlePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var manifest = BundleReader.ReadManifest(moduleBundlePath);
        using var file = File.OpenRead(moduleBundlePath);
        using var archive = new ZipArchive(file, ZipArchiveMode.Read);
        var flat = archive.Entries
            .Where(e => e.FullName.StartsWith(NuGetPackageWriter.ModuleFolder + "/", StringComparison.Ordinal)
                        && e.FullName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                        && !e.FullName[(NuGetPackageWriter.ModuleFolder.Length + 1)..].Contains('/'))
            .OrderBy(e => e.FullName, StringComparer.Ordinal)
            .ToList();
        var name = manifest?.Module?.AssemblyName;
        if (string.IsNullOrWhiteSpace(name))
        {
            if (flat.Count != 1)
                throw new RegistryRefusedException(
                    $"cannot identify the module's entry assembly (no manifest module.assemblyName; "
                    + $"{NuGetPackageWriter.ModuleFolder}/ holds {flat.Count} dll(s))");
            name = Path.GetFileNameWithoutExtension(flat[0].FullName);
        }
        var entry = archive.GetEntry($"{NuGetPackageWriter.ModuleFolder}/{name}.dll")
            ?? throw new RegistryRefusedException(
                $"{NuGetPackageWriter.ModuleFolder}/{name}.dll is missing from the bundle");

        var carried = ImmutableArray.CreateBuilder<SealedModuleAssembly>(flat.Count);
        cancellationToken.ThrowIfCancellationRequested();
        carried.Add(new SealedModuleAssembly(name, MvidOf(entry), IsEntry: true));
        foreach (var sibling in flat)
        {
            var simple = Path.GetFileNameWithoutExtension(sibling.FullName);
            if (string.Equals(simple, name, StringComparison.Ordinal) || !IsPlatformAssemblyName(simple))
                continue;
            cancellationToken.ThrowIfCancellationRequested();
            carried.Add(new SealedModuleAssembly(simple, MvidOf(sibling), IsEntry: false));
        }
        return carried.ToImmutable();
    }

    /// <summary>The MVID of one archived assembly, in the dependency-record spelling. Inflated into
    /// memory (a zip entry is not seekable, and <c>PEReader</c> needs to seek).</summary>
    private static string MvidOf(ZipArchiveEntry entry)
    {
        if (entry.Length is < 0 or > int.MaxValue)
            throw new RegistryRefusedException(
                $"{entry.FullName} declares an implausible length ({entry.Length} bytes) — the module bundle is corrupt");
        using var stream = entry.Open();
        using var bytes = new MemoryStream((int)entry.Length);
        stream.CopyTo(bytes);
        bytes.Position = 0;
        using var pe = new PEReader(bytes);
        var metadata = pe.GetMetadataReader();
        return CompiledDependencies.MvidScheme
               + metadata.GetGuid(metadata.GetModuleDefinition().Mvid).ToString("N");
    }

    /// <summary>The names that bind by a strictly synchronised <c>AssemblyVersion</c> and therefore
    /// collapse to ONE identity in a loaded process — the same predicate
    /// <c>MeshWeaver.Plugin.Build.DepsClosure</c> uses to decide what the platform side owns.</summary>
    private static bool IsPlatformAssemblyName(string name) =>
        name.StartsWith("MeshWeaver.", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "MeshWeaver", StringComparison.OrdinalIgnoreCase);

    /// <summary>Which bundle, from which source, sealed the first copy of one assembly name, and
    /// whether it was that bundle's DECLARED module or a sibling riding beside it.</summary>
    private readonly record struct SealedCopy(string Mvid, string Source, string Bundle, bool IsEntry);

    /// <summary>One sealed module bundle as read: its source, file name, path, the module version its
    /// manifest states (<see cref="PluginBundleClient.DeclaredModuleVersion"/>, null when it states
    /// none), and every <c>MeshWeaver.*</c> assembly it carries — the declared entry first.</summary>
    internal sealed record ObservedModuleBundle(
        string Source, string Bundle, string Path, string? Version, ImmutableArray<SealedModuleAssembly> Carried);

    /// <summary>
    /// 🚨 The module bundles another bundle SUPERSEDES (MeshWeaver.Plugins#7936): a bundle is
    /// superseded when ANOTHER bundle declares the same module (the entry assembly's name) at a
    /// STRICTLY newer version. Versions compare numerically on their dotted core (<c>4.13.1</c> is
    /// newer than <c>4.4.1</c>; <c>-ci.5</c> and <c>+sha</c> suffixes are ignored). A bundle whose
    /// version, or every rival's, cannot be read is never superseded — unknown is not older — and
    /// equal versions keep both, so a divergence between them stays a conflict. Pure.
    /// </summary>
    /// <param name="bundles">Every module bundle read under one identity.</param>
    /// <returns>Each superseded bundle → the bundle that supersedes it (the newest declaring the module).</returns>
    internal static ImmutableDictionary<ObservedModuleBundle, ObservedModuleBundle> SupersededModuleBundles(
        IReadOnlyList<ObservedModuleBundle> bundles)
    {
        var versioned = bundles
            .Where(b => b.Carried.Length > 0 && b.Carried[0].IsEntry)
            .Select(b => (Bundle: b, Module: b.Carried[0].Name, Version: ComparableModuleVersion(b.Version)))
            .Where(b => b.Version is not null)
            .ToList();
        var newest = versioned
            .GroupBy(b => b.Module, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(b => b.Version).First(), StringComparer.Ordinal);
        return versioned
            .Where(b => b.Version < newest[b.Module].Version)
            .ToImmutableDictionary(b => b.Bundle, b => newest[b.Module].Bundle);
    }

    /// <summary>A module version as a comparable <see cref="Version"/> (<c>4.13.1</c>,
    /// <c>4.13.1-ci.5</c> and <c>4.13.1+abc</c> all read as 4.13.1), or null when it is absent or
    /// not a dotted number — the same reading as the prebuilt seeding pass's supersession rule.</summary>
    internal static Version? ComparableModuleVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return null;
        var core = version.Trim().Split('-', '+')[0];
        return System.Version.TryParse(core, out var parsed) ? parsed : null;
    }

    /// <summary>How a copy reached the sealed set — the half of a conflict line that tells an
    /// operator which producer to change.</summary>
    private static string RoleOf(bool isEntry) =>
        isEntry ? "as the declared module of" : "as a sibling riding";

    /// <summary>
    /// The per-NodeType dependency records one sealed bundle carries. EMPTY when the archive carries
    /// no manifest entry or its manifest lists no records (a legacy bundle — nothing to judge, not an
    /// error); EMPTY and LOGGED when the bundle is not a readable archive or its manifest does not
    /// parse.
    ///
    /// <para>🚨 Per-bundle, never per-identity. The first cut let a bundle that was not a zip throw
    /// out of <see cref="Read"/>'s outer catch, so ONE unreadable file made the whole identity
    /// <see cref="ReleaseArtifacts.Unreadable"/> AND lost the resolved framework identity — which is
    /// how core #3187 reddened MeshWeaver.Plugins main within the hour: its catalogue tests publish
    /// bundles as literal bytes and pin the contract this observation had before records existed
    /// (presence counts, the identity resolves, names match case-insensitively). Those rules still
    /// hold. A bundle without readable records simply has nothing for the consistency check to
    /// judge, exactly as a legacy bundle recorded before #1707 slice 2 has none.</para>
    /// </summary>
    private static (IReadOnlyList<BundleDependencyRecord> Records, BundlePlatformRange? Range) ManifestFactsOf(
        string bundlePath, string bundleFileName, ILogger? logger)
    {
        var id = StripZip(bundleFileName);
        BundleReader.Manifest? manifest;
        try
        {
            manifest = BundleReader.ReadManifest(bundlePath);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or System.Text.Json.JsonException)
        {
            logger?.LogWarning(ex,
                "ReleaseAvailability: sealed bundle {Bundle} carries no readable manifest — it counts "
                + "for presence, and its dependency records cannot be checked for consistency",
                bundlePath);
            // 🚨 Unreadable, never "no range declared": an open range would clear a declared break.
            return ([], new BundlePlatformRange(null, null) { Unreadable = $"{ex.GetType().Name}: {ex.Message}" });
        }
        var records = new List<BundleDependencyRecord>();
        foreach (var assembly in manifest?.Assemblies ?? [])
        {
            if (assembly.Dependencies is null || string.IsNullOrEmpty(assembly.NodePath))
                continue;
            records.Add(new BundleDependencyRecord(
                id, assembly.NodePath,
                assembly.Dependencies.ToImmutableDictionary(StringComparer.Ordinal)));
        }
        // The declared platform RANGE (policy platform-backwards-compatibility): absent fields are
        // an unknown floor and an open ceiling, and a bundle declaring neither contributes nothing.
        var range = manifest is null
                    || (string.IsNullOrWhiteSpace(manifest.ProducerPlatformVersion)
                        && string.IsNullOrWhiteSpace(manifest.PlatformCeiling))
            ? null
            : new BundlePlatformRange(
                string.IsNullOrWhiteSpace(manifest.ProducerPlatformVersion) ? null : manifest.ProducerPlatformVersion,
                string.IsNullOrWhiteSpace(manifest.PlatformCeiling) ? null : manifest.PlatformCeiling);
        return (records, range);
    }

    private static string StripZip(string bundleFileName) =>
        bundleFileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? bundleFileName[..^4]
            : bundleFileName;

    /// <summary>
    /// The declared platform RANGE of every bundle sealed under one identity (key) directory, by
    /// bundle id — manifests only, no assembly is inflated. What the roll gate reads for the build
    /// an environment RUNS (its own key's publication), so a ceiling the installed bytes declare is
    /// honoured (policy <c>platform-backwards-compatibility</c>). Total: an unreadable root or source
    /// contributes nothing, which is an open ceiling — the ordinary path — never a hold.
    /// </summary>
    /// <param name="publishedRoot">The published bundle root.</param>
    /// <param name="identity">The identity (compatibility key) whose publications to read.</param>
    /// <param name="logger">Diagnostics.</param>
    public static (ImmutableDictionary<string, BundlePlatformRange> Ranges, string? Refusal) RangesForIdentity(
        string? publishedRoot, string? identity, ILogger? logger = null)
    {
        var ranges = ImmutableDictionary.CreateBuilder<string, BundlePlatformRange>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(publishedRoot) || string.IsNullOrWhiteSpace(identity))
            return (ranges.ToImmutable(), null);
        var identityDirectory = Path.Combine(publishedRoot, identity);
        try
        {
            // 🚨 THE ENUMERATION DECIDES, never `Directory.Exists` — which answers false for an
            // absent directory (nothing published for this key: an answer) AND for an unreachable
            // share (no answer at all). Only DirectoryNotFoundException is the absence.
            foreach (var sourceDirectory in Directory.EnumerateDirectories(identityDirectory).OrderBy(d => d, StringComparer.Ordinal))
            {
                var (publication, complete) = CompletePublicationOf(sourceDirectory, logger);
                if (complete is null)
                    continue;
                foreach (var bundle in complete)
                    if (ManifestFactsOf(Path.Combine(publication, bundle), bundle, logger).Range is { } range)
                        ranges[StripZip(bundle)] = range;
            }
        }
        catch (DirectoryNotFoundException) when (!Path.Exists(identityDirectory))
        {
            return (ranges.ToImmutable(), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(ex,
                "ReleaseAvailability: could not read the declared platform ranges under {Directory} — "
                + "the installed builds' ceilings are UNKNOWN, never open", identityDirectory);
            return (ranges.ToImmutable(), $"{ex.GetType().Name}: {ex.Message}");
        }
        return (ranges.ToImmutable(), null);
    }

    private static IEnumerable<string> SealedBundleNames(string identityDirectory, ILogger? logger)
    {
        foreach (var sourceDirectory in Directory.EnumerateDirectories(identityDirectory))
            foreach (var name in CompleteBundlesOf(sourceDirectory, logger) ?? [])
                yield return name;
    }

    /// <summary>
    /// 🚨 THE completeness rule, in ONE place: the bundle names a source directory lists in its
    /// sentinel when — and only when — the sentinel is present AND every bundle it lists is on
    /// disk. <c>null</c> means the publication is torn and the source counts for nothing.
    ///
    /// <para>Both readings go through here on purpose. A per-source answer that keyed on the
    /// sentinel alone (and a per-bundle answer that did not) would disagree about the same
    /// directory, and the one that said "ready" would be the optimistic one — which is precisely
    /// the direction a gate must never be wrong in.</para>
    /// </summary>
    /// <summary>
    /// The bundle names one source's SEALED publication lists, or null when the publication is
    /// torn (no sentinel, or a listed bundle absent). This is THE rule for "what may be served
    /// from this directory" — the registry's prebuilt route reads through it so a consumer can
    /// never be handed a torn set the boot seeder itself would refuse.
    /// </summary>
    public static IReadOnlyList<string>? SealedBundlesOf(string sourceDirectory, ILogger? logger = null)
        => CompleteBundlesOf(sourceDirectory, logger);

    /// <summary>
    /// The same reading as <see cref="SealedBundlesOf"/>, but it also says WHY a publication is
    /// unreadable and WHICH publication a readable one is (#3401).
    ///
    /// <para>🚨 Torn and "no such bundle" are different facts and a consumer must be able to tell
    /// them apart. The publisher UNSEALS before it republishes — <c>publish-bake-bundles.sh</c>
    /// deletes the sentinel first, uploads, and re-seals LAST, deliberately, so nobody can read a
    /// mix of old and new bundles. A reader whose request lands inside that window is looking at a
    /// publication that is being replaced right now, which is transient and self-healing; a reader
    /// asking for a name the seal does not list is making a permanent mistake. Collapsing both to
    /// 404 is what made MeshWeaver.Manufacturing's 2026-09-06 red read as "the bundle is gone"
    /// when the bundle was served intact 20 minutes later.</para>
    ///
    /// <para><b>The generation</b> identifies one publication INSTANCE. A consumer that reads the
    /// index and then fetches N bundles is doing N+1 reads of a directory that can be resealed
    /// underneath it; carrying the generation lets the server refuse a fetch that would silently
    /// mix bytes from two publications. It folds the seal's listing together with the moment the
    /// seal was written, so any reseal changes it even when the bundle NAMES are identical.</para>
    /// </summary>
    public static SealedPublicationReading SealedPublicationOf(
        string sourceDirectory, ILogger? logger = null)
    {
        // 🚨 #3461: resolve the publication pointer ONCE, here, and hand the resolved directory
        // back on the reading. Every path this publication's bytes live at is composed under
        // `Directory` — a caller that resolves and then composes against `sourceDirectory` would
        // read the flat layout while reporting the generation's, which is a wrong answer rather
        // than a missing one, and both paths exist during the migration.
        var directory = ShippedPrebuiltBundles.PublicationDirectoryOf(sourceDirectory, logger);
        var sentinel = Path.Combine(
            directory, ShippedPrebuiltBundles.CompletionSentinelFileName);
        var lines = ReadSealLines(sentinel);
        if (lines is null)
            return new SealedPublicationReading(
                null, null,
                "the publication is being republished right now (no completion sentinel) — the "
                + "publisher removes it before uploading and restores it last, so this is a "
                + "transient window, not a missing publication") { Directory = directory };

        var listed = lines
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToList();
        if (listed.FirstOrDefault(name => !File.Exists(Path.Combine(directory, name)))
            is { } missing)
            return new SealedPublicationReading(
                null, null,
                $"the publication is torn — its seal lists '{missing}', which is not on disk")
            { Directory = directory };

        return new SealedPublicationReading(listed, GenerationOf(sentinel, listed), null)
        {
            Directory = directory,
        };
    }

    /// <summary>
    /// A short, stable token for one publication INSTANCE: the seal's listing plus the instant the
    /// seal was written. The timestamp is what makes a reseal to an identical bundle list a
    /// DIFFERENT generation — which it is, because the bytes behind those names may have changed.
    /// </summary>
    private static string GenerationOf(string sentinel, IReadOnlyList<string> listed)
    {
        var material =
            $"{File.GetLastWriteTimeUtc(sentinel).Ticks}\n{string.Join("\n", listed)}";
        var hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(material));
        return Convert.ToHexStringLower(hash.AsSpan(0, 8));
    }

    private static IReadOnlyList<string>? CompleteBundlesOf(string sourceDirectory, ILogger? logger)
        => CompletePublicationOf(sourceDirectory, logger).Bundles;

    // The publisher removes the seal before replacing a publication. File.Exists followed by
    // ReadAllLines races that removal (#3876): only the open can decide whether it is readable.
    // Other I/O failures must still surface; they do not establish an absent seal.
    //
    // 🚨 ONE implementation, in ShippedPrebuiltBundles beside the sentinel's own name — the boot
    // seeder reads the same file and cannot reference this assembly (MeshWeaver.PluginCatalog
    // depends on MeshWeaver.Hosting, not the reverse). A second copy here is how the seeder came
    // to keep the racing File.Exists after the catalogue readers had been fixed.
    internal static string[]? ReadSealLines(string sentinel, Func<string, string[]>? readLines = null)
        => ShippedPrebuiltBundles.ReadSealLines(sentinel, readLines);

    /// <summary>
    /// The same reading as <see cref="CompleteBundlesOf"/>, plus the directory the bytes are
    /// actually in — the generation this source's pointer names, or the source directory itself
    /// (#3461). Every caller that composes a path under a publication takes it from here rather
    /// than resolving a second time; see
    /// <c>ShippedPrebuiltBundles.PublicationDirectoryOf</c>.
    /// </summary>
    private static (string Directory, IReadOnlyList<string>? Bundles) CompletePublicationOf(
        string sourceDirectory, ILogger? logger)
        => CompletePublicationOf(sourceDirectory, logger, CancellationToken.None);

    /// <summary><see cref="CompletePublicationOf(string, ILogger?)"/> from a pooled walk: the pointer
    /// is resolved under <paramref name="cancellationToken"/>, and it is checked before the seal is read
    /// and before each listed bundle is probed (review on #7121). A cancel propagates; it is never a
    /// torn publication.</summary>
    private static (string Directory, IReadOnlyList<string>? Bundles) CompletePublicationOf(
        string sourceDirectory, ILogger? logger, CancellationToken cancellationToken)
    {
        var directory = ShippedPrebuiltBundles.ResolvePublicationPointer(sourceDirectory, cancellationToken, logger).Directory;
        cancellationToken.ThrowIfCancellationRequested();
        var sentinel = Path.Combine(
            directory, ShippedPrebuiltBundles.CompletionSentinelFileName);
        var lines = ReadSealLines(sentinel);
        if (lines is null)
        {
            logger?.LogInformation(
                "ReleaseAvailability: {SourceDirectory} carries no {Sentinel} — the publication "
                + "is torn, so its bundles do not count as available",
                directory, ShippedPrebuiltBundles.CompletionSentinelFileName);
            return (directory, null);
        }

        var listed = lines
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToList();
        if (listed.Any(name =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return !File.Exists(Path.Combine(directory, name));
            }))
        {
            logger?.LogInformation(
                "ReleaseAvailability: {SourceDirectory} is sealed but a listed bundle is "
                + "absent — the publication is torn, so its bundles do not count as available",
                directory);
            return (directory, null);
        }

        return (directory, listed);
    }

    /// <summary>A predicate's step boundary: throws when <paramref name="cancellationToken"/> is
    /// cancelled, else true — so a LINQ probe over a listing checks the token before each probe.</summary>
    private static bool CheckedFor(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return true;
    }

    private static bool IsComplete(string sourceDirectory, ILogger? logger) =>
        CompleteBundlesOf(sourceDirectory, logger) is not null;

    /// <summary>
    /// What a source directory's sentinel DECLARES was shipped, without verifying that each listed
    /// bundle is still on disk. Null when there is no sentinel at all.
    ///
    /// <para>🚨 <b>Deliberately weaker than <see cref="CompleteBundlesOf"/>, and only ever used for
    /// the DENOMINATOR (#3441).</b> Two reasons, and both point the same way:</para>
    ///
    /// <para><b>Semantics.</b> "Has this package ever shipped a bake?" is answered by the
    /// publisher's own declaration. Whether every byte is still present is a question about what
    /// can be ADOPTED NOW — the numerator — which <see cref="ArtifactsForIdentity"/> answers with
    /// the full check, for the target identity, where it decides the verdict. Being INCLUSIVE here
    /// is the safe direction: a publication that once listed a package keeps that package in the
    /// set of things the gate asks about, which can only HOLD a roll, never exempt one.</para>
    ///
    /// <para><b>Cost, which is a correctness concern here.</b> The denominator reads EVERY identity
    /// the root holds, and the published root is a network share (Azure Files over SMB on AKS).
    /// Verifying presence would cost one stat per bundle per source per identity — on the order of
    /// thousands of round trips per poll tick once identities accumulate — against a gate whose
    /// whole verdict is bounded at 60 s. Blowing that bound answers
    /// <see cref="PackageAvailabilityKind.Indeterminate"/>, which HOLDS: a denominator expensive
    /// enough to time out would freeze every environment, turning this gate into the outage it
    /// exists to prevent. Reading the sentinel alone is one file read per source.</para>
    /// </summary>
    /// <param name="publication">The publication directory — <b>already resolved</b> by the caller
    /// (<see cref="ShippedPrebuiltBundles.ResolvePublicationPointer(string, ILogger)"/>), because the caller is the
    /// one that must tell "this source declares nothing" from "the pointer could not be followed".</param>
    private static IReadOnlyList<string>? DeclaredBundlesOf(string publication)
    {
        var sentinel = Path.Combine(
            publication,
            ShippedPrebuiltBundles.CompletionSentinelFileName);
        return ReadSealLines(sentinel)?.Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToList();
    }

    /// <summary>
    /// Which sources are COMPLETE under one identity — the BUILD gate's question (#1755), asked per
    /// producing repo rather than per package.
    ///
    /// <para>🚨 "Sealed" is the sentinel AND every bundle it lists, exactly as
    /// <see cref="SealedBundlesForIdentity"/> and the boot seeder judge it. Keying on the sentinel
    /// alone would call a torn-beyond-the-seal publication ready and let a downstream repo build
    /// against an upstream whose bytes are not all there — while the portal that later reads the
    /// same directory would skip it whole. The two readings must never disagree.</para>
    /// </summary>
    public static IReadOnlySet<string> SealedSources(
        string? publishedRoot, string? identity, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(publishedRoot) || string.IsNullOrWhiteSpace(identity))
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var identityDirectory = Path.Combine(publishedRoot, identity);
        if (!Directory.Exists(identityDirectory))
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return Directory.EnumerateDirectories(identityDirectory)
            .Where(d => IsComplete(d, logger))
            .Select(d => Path.GetFileName(d)!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The sub-directory of a sealed publication holding the module bundles its bake
    /// composed, and the index that lists them. Mirrored in
    /// <c>.github/scripts/publish-bake-bundles.sh</c> and <c>compose-sealed-modules.sh</c>.</summary>
    public const string ModulesDirectoryName = "modules";

    /// <summary>The module set's own listing — written strictly before the publication's
    /// <c>_complete</c>, so a sealed publication either carries its module set or predates
    /// module sealing altogether.</summary>
    public const string ModulesIndexFileName = "_index";

    /// <summary>
    /// 🚨 The module bundles one source's SEALED publication composed — the exact bytes its
    /// NodeType assemblies were built against (MeshWeaver#2698). A consumer pinned to this
    /// identity must compose THESE; the registry's package endpoint serves the module's own
    /// lane's last build under an unmoved version, and a gate that composed it judged assemblies
    /// built against one <c>MeshWeaver.AI</c> while holding another — the boot seeder declined
    /// every one ("dependency record mismatch"), fleet-wide, with no diff in any repo.
    ///
    /// <para><see cref="ModuleSetReading.Modules"/> is <c>null</c> with a
    /// <see cref="ModuleSetReading.Refusal"/> when the publication is torn (no seal, or a listed
    /// bundle absent — the same rule as <see cref="SealedBundlesOf"/>), when it PREDATES module
    /// sealing (no <c>modules/_index</c>: republish the source, which
    /// <c>publish-bake-bundles.sh</c> does on its next run), or when the index names a bundle
    /// that is absent or not a bare name. It is EMPTY, not null, when the bake composed nothing —
    /// a reader can tell "composed nothing" from "predates module sealing".</para>
    ///
    /// <para>🚨 An index that is absent AT THE OPEN having been there a moment ago is the
    /// republish window, not a publication that predates module sealing, and it sets
    /// <see cref="ModuleSetReading.PublicationUnavailable"/> so the HTTP readers keep answering
    /// 503 + <c>Retry-After</c> (or 404 once the identity directory itself is gone) rather than
    /// telling a satellite gate to give up (#3876).</para>
    /// </summary>
    public static ModuleSetReading SealedModulesOf(string sourceDirectory, ILogger? logger = null)
        => ReadModuleSet(sourceDirectory, logger, null);

    // Internal for the ModuleIndexRemovedMidRead pin (InternalsVisibleTo): the index has to go away
    // AT the open, which is the only way to exercise that race deterministically — the same seam,
    // for the same reason, as ShippedPrebuiltBundles.ReadSealLines' own `readLines` (#3885).
    //
    // 🚨 A distinct NAME rather than an overload of SealedModulesOf. An added overload makes every
    // bare `<see cref="SealedModulesOf"/>` ambiguous — CS0419, an ERROR under the -warnaserror this
    // repo and every dependent build with, and one no cross-repo gate can see (it is not a removal
    // and not an interface addition). It reddened this very file on the first build, and a satellite
    // holding the same bare cref would have found out only when it moved its platform pin.
    internal static ModuleSetReading ReadModuleSet(
        string sourceDirectory, ILogger? logger, Func<string, string[]>? readIndex)
        => ReadModuleSetObservingToken(sourceDirectory, logger, readIndex, CancellationToken.None);

    /// <summary><see cref="ReadModuleSet"/> from a pooled walk: the seal verification and each listed
    /// module bundle's probe check <paramref name="cancellationToken"/> first (review on #7121).</summary>
    internal static ModuleSetReading ReadModuleSetObservingToken(
        string sourceDirectory, ILogger? logger, Func<string, string[]>? readIndex,
        CancellationToken cancellationToken)
    {
        // 🚨 #3461: one resolution, handed back on the reading. `publication` is the directory the
        // bytes are in; the module set is `<publication>/modules`, never `<source>/modules`.
        var (publication, complete) = CompletePublicationOf(sourceDirectory, logger, cancellationToken);
        if (complete is null)
            return new(null, "no sealed publication")
            { Directory = publication, PublicationUnavailable = true };
        var directory = Path.Combine(publication, ModulesDirectoryName);
        var index = Path.Combine(directory, ModulesIndexFileName);
        // 🚨 #3876: the OPEN decides absence here too. `File.Exists(index)` leading an unguarded
        // `File.ReadAllLines(index)` is the same racing pair the seal readers shed — the publisher
        // replaces a publication several times an hour during a release and retention removes whole
        // identity directories, so the index observed by the probe was gone by the time the read
        // opened it, and the FileNotFoundException (or DirectoryNotFoundException, which is what a
        // removed parent throws) reached ExceptionHandlerMiddleware as a 500 on the module routes.
        cancellationToken.ThrowIfCancellationRequested();
        var lines = ReadSealLines(index, readIndex);
        if (lines is null)
        {
            // 🚨 Absent at the open has TWO causes needing OPPOSITE answers, and the SEAL tells
            // them apart — no second probe of the same file, which is what made the race. The
            // publisher writes `modules/_index` strictly BEFORE `_complete` and removes `_complete`
            // FIRST when it replaces or reclaims a publication, so:
            //   • the seal still reads  ⇒ this publication is intact and simply has no module set:
            //     it predates module sealing. PERMANENT — the caller must republish the source.
            //   • the seal has gone too ⇒ the publication is being replaced (or reclaimed) right
            //     now. TRANSIENT — PublicationUnavailable, which the HTTP readers turn into
            //     503 + Retry-After while the directory is there and 404 once it is not.
            // Collapsing the second into the first would tell a satellite gate to give up on a
            // publication that is ninety seconds from existing.
            var sentinel = Path.Combine(
                publication, ShippedPrebuiltBundles.CompletionSentinelFileName);
            if (ReadSealLines(sentinel) is null)
            {
                logger?.LogInformation(
                    "ReleaseAvailability: {SourceDirectory} lost its {Modules}/{Index} and its seal "
                    + "while this read was in flight — the publication is being replaced or "
                    + "reclaimed right now, which is transient; a consumer re-reads it",
                    publication, ModulesDirectoryName, ModulesIndexFileName);
                return new(null,
                    $"the publication is being replaced right now — its {ModulesDirectoryName}/{ModulesIndexFileName} "
                    + "and its completion sentinel both went away while this read was in flight")
                { Directory = publication, PublicationUnavailable = true };
            }
            logger?.LogInformation(
                "ReleaseAvailability: {SourceDirectory} is sealed but carries no {Modules}/{Index} — "
                + "it predates module sealing, so a consumer cannot compose from it until it is republished",
                publication, ModulesDirectoryName, ModulesIndexFileName);
            return new(null,
                $"the publication is sealed but carries no module set ({ModulesDirectoryName}/{ModulesIndexFileName}) — "
                + "it predates module sealing; republish the source under a platform that seals module sets")
            { Directory = publication };
        }
        var listed = lines
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToList();
        var bad = listed.FirstOrDefault(name =>
            CheckedFor(cancellationToken) && name.IndexOfAny(['/', '\\', ':']) >= 0 || name == "." || name == ".."
            || !File.Exists(Path.Combine(directory, name)));
        if (bad is not null)
        {
            logger?.LogInformation(
                "ReleaseAvailability: {SourceDirectory} lists module bundle '{Bundle}' that is absent "
                + "or not a bare name — the module set is torn, so a consumer cannot compose from it",
                publication, bad);
            return new(null, $"the module set is torn: '{bad}' is listed in {ModulesDirectoryName}/{ModulesIndexFileName} but absent (or not a bare name)")
            { Directory = publication };
        }
        return new(listed, null) { Directory = publication };
    }
}

/// <summary>One reading of a sealed publication's module set: the listed bundle names, or
/// <c>null</c> with the reason a consumer must not compose from it.</summary>
public sealed record ModuleSetReading(IReadOnlyList<string>? Modules, string? Refusal)
{
    /// <summary>The publication itself is unsealed or torn, rather than a sealed publication
    /// with no usable module index. HTTP readers preserve the transient publication response.</summary>
    public bool PublicationUnavailable { get; init; }

    /// <summary>
    /// 🚨 The directory the module bundles are actually IN (#3461) — the generation this source's
    /// <c>_current</c> pointer names, or the source directory itself in the flat layout. Compose
    /// <c>&lt;Directory&gt;/modules/&lt;bundle&gt;</c>, NEVER
    /// <c>&lt;sourceDirectory&gt;/modules/&lt;bundle&gt;</c>: during the migration both exist, so
    /// composing against the source directory reads the wrong publication's bytes and says
    /// nothing. Null only on a reading nobody produced through
    /// <c>PublishedBundleCatalogue.SealedModulesOf</c> (a hand-built one in a test).
    /// </summary>
    public string? Directory { get; init; }
}

/// <summary>
/// One reading of a source's sealed publication (#3401): the bundle names and the generation that
/// identifies this publication instance, or <c>null</c> bundles with the reason it cannot be read.
/// <paramref name="TornReason"/> is non-null exactly when <paramref name="Bundles"/> is null.
/// </summary>
public sealed record SealedPublicationReading(
    IReadOnlyList<string>? Bundles, string? Generation, string? TornReason)
{
    /// <summary>
    /// 🚨 The directory the sealed bytes are actually IN (#3461) — the generation this source's
    /// <c>_current</c> pointer names, or the source directory itself in the flat layout. Compose
    /// every bundle path under THIS, never under the source directory handed in: during the
    /// migration both exist, so composing against the source directory serves the wrong
    /// publication's bytes under this reading's generation — which is the mix the generation
    /// exists to prevent. Null only on a reading nobody produced through
    /// <c>PublishedBundleCatalogue.SealedPublicationOf</c> (a hand-built one in a test).
    /// </summary>
    public string? Directory { get; init; }
}

/// <summary>
/// One <c>MeshWeaver.*</c> assembly a sealed module bundle carries, and the build it is
/// (<c>mvid:&lt;N&gt;</c>). <paramref name="IsEntry"/> separates the bundle's DECLARED module — the
/// one an instance registers, and therefore the one a dependency record must name — from a sibling
/// RIDING beside it because it is module-owned and exists nowhere in <c>/app</c>
/// (<see href="../ModuleClosureAccounting">Module Closure Accounting</see>). Both must be the same
/// build for one framework identity; only the entry defines what the identity's module IS (#3221).
/// </summary>
/// <param name="Name">The assembly's simple name.</param>
/// <param name="Mvid">Its MVID in the dependency-record spelling (<c>mvid:&lt;32 hex&gt;</c>).</param>
/// <param name="IsEntry">True for the bundle's declared module, false for a riding sibling.</param>
public readonly record struct SealedModuleAssembly(string Name, string Mvid, bool IsEntry);

/// <summary>One reading of the catalogue: what the target release turned out to be, and what was
/// published for it.</summary>
/// <param name="Target">The release, with its framework identity resolved (or not).</param>
/// <param name="Artifacts">What is sealed for it.</param>
public sealed record ReleaseObservation(ReleaseTarget Target, ReleaseArtifacts Artifacts);

/// <summary>
/// Every platform release a published root carries a marker for — the roll selector's candidate
/// universe (#3479).
/// </summary>
/// <param name="Versions">The release versions, ordinal-sorted for determinism. 🚨 That is NOT
/// SemVer order: the caller orders them, because it owns the version rules and the update policy.
/// </param>
/// <param name="Refusal">Why the listing could not be made, or null when it was. Non-null is a
/// HOLD — an absent or unreadable marker directory on a deployment that declares it consumes CI
/// bakes is a mis-mount, not evidence that nothing is published.</param>
public sealed record PublishedReleaseCatalogue(
    ImmutableArray<string> Versions, string? Refusal)
{
    /// <summary>A listing that could not be made — the fail-safe constructor.</summary>
    public static PublishedReleaseCatalogue Unreadable(string reason) => new([], reason);
}

/// <summary>
/// What ONE framework-identity directory declares, as
/// <see cref="PublishedBundleCatalogue.DeclaredBundlesUnderIdentity"/> read it.
/// </summary>
/// <param name="Declared">The bundle names every SEALED source under the identity lists, as the
/// sentinels spell them (extensions still on — <see cref="ReleaseArtifacts.Of"/> normalises).</param>
/// <param name="Refusal">Why the identity could not be read, or null when it was. 🚨 Non-null is a
/// HOLD for the whole floor and is NEVER remembered by <see cref="SealedBundleFloorCache"/>: a
/// cached refusal would latch one transient share fault into a permanent freeze.</param>
internal sealed record IdentityDeclaration(IReadOnlyList<string> Declared, string? Refusal);

/// <summary>
/// What ONE source directory declares, as
/// <see cref="PublishedBundleCatalogue.DeclaredBundlesOfSource(string, ILogger)"/> read it.
/// </summary>
/// <param name="Declared">The bundle names its seal lists, or <c>null</c> when it carries no seal at
/// all — a source mid-publication, or one whose bake died before sealing. Null contributes nothing
/// and is NOT a refusal: the boot seeder would skip such a directory too.</param>
/// <param name="Refusal">Why what this source declares could not be read, or null. 🚨 Non-null is a
/// HOLD for the whole floor and is never remembered.</param>
internal sealed record SourceDeclaration(IReadOnlyList<string>? Declared, string? Refusal);

/// <summary>
/// 🚨 The deployment gate's DENOMINATOR (#3441) — what a published root has ever demonstrably been
/// able to serve, read across every framework identity it holds rather than from the one identity
/// the gate is about to judge. See
/// <see cref="PublishedBundleCatalogue.EverSealedBundles(string?, Microsoft.Extensions.Logging.ILogger?)"/>
/// for why the denominator may not be taken from the artifact under judgement.
/// </summary>
/// <param name="Bundles">Every bundle id sealed under ANY identity in the root, extension
/// stripped and case-insensitive — the same spelling <see cref="ReleaseArtifacts.SealedBundles"/>
/// uses, so the two sets compare directly.</param>
/// <param name="Identities">How many framework-identity directories carried at least one SEALED
/// source. 🚨 ZERO is the load-bearing value: it means this root serves no bakes at all, so
/// "package X has never been sealed" carries NO information about X and must not be read as an
/// exemption. A caller that cannot tell that case apart is back to a denominator that can be
/// vacuously empty.</param>
/// <param name="Refusal">Why the root could not be READ, or null when it was. 🚨 Non-null is a HOLD
/// and never an exemption: an absent or unreadable root on a deployment that declares it consumes
/// CI bakes is a mis-mount or an IO incident, not evidence that nothing is published. Collapsing
/// "could not look" into "nothing here" is the vacuity this type exists to remove.</param>
public sealed record SealedBundleFloor(
    ImmutableHashSet<string> Bundles, int Identities, string? Refusal = null)
{
    /// <summary>A root that was READ and holds no sealed publication under any identity.</summary>
    public static SealedBundleFloor Empty { get; } =
        new(ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase), 0);

    /// <summary>An observation that could not be made — the fail-safe constructor.</summary>
    public static SealedBundleFloor Unreadable(string reason) =>
        new(ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase), 0, reason);

    /// <summary>Whether this root serves CI bakes at all — the precondition for reading an absent
    /// bundle as "this package ships no content" rather than as "we have observed nothing".
    /// False for an unreadable observation too, which is why callers must test
    /// <see cref="Refusal"/> FIRST: the two share this answer and mean opposite things.</summary>
    public bool ServesBakes => Refusal is null && Identities > 0;
}
