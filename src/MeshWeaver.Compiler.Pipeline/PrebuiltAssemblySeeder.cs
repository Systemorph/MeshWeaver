using System.Collections.Immutable;
using System.Reactive.Linq;
using MeshWeaver.Data;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using MeshWeaver.Compiler;
namespace MeshWeaver.Graph.Configuration;

/// <summary>
/// Adopts an assembly that was compiled somewhere else — CI, a bake service, an installed package —
/// as a NodeType's build, so the portal never compiles what has already been compiled.
///
/// <para>See <c>Doc/Architecture/PluginPackaging</c> for how such an assembly is produced. This is
/// the consuming half.</para>
/// </summary>
public static class PrebuiltAssemblySeeder
{
    /// <summary>
    /// Deployment opt-in that turns the compile FALLBACK into a NAMED, early error: a mesh that
    /// sets <c>Modules:RequirePrebuilt</c> to <c>true</c> refuses to Roslyn-compile module content
    /// whose prebuilt assemblies are missing — the miss fails the install/update immediately,
    /// naming the package, the registry, the framework identity/architecture and the fix
    /// (publish or rebake the bundle for this lane) instead of quietly compiling.
    ///
    /// <para>🚨 <b>Default OFF.</b> Compiling stays the correct fallback wherever the bake lanes do
    /// not yet cover the mesh's identity (local/dev meshes, CI's disposable meshes, the bake mesh
    /// itself — those are the places compiling remains legal). A PRODUCTION portal opts in because
    /// its invariant is "the runtime artifact of a module is a baked DLL": a silent compile there
    /// is a distribution failure being papered over — the 2026-08-25 Store incident's
    /// "carried no assemblies — compiling instead" family. Design of record:
    /// Systemorph/MeshWeaver#2193 §A. Sibling policy key:
    /// <c>NodeTypeEnrichmentHelpers.AutoRecycleConfigKey</c> (convergence after a publish).</para>
    /// </summary>
    public const string RequirePrebuiltConfigKey = "Modules:RequirePrebuilt";

    /// <summary>Reads <see cref="RequirePrebuiltConfigKey"/> — absent or unparseable means OFF,
    /// the compile-fallback default. Never throws.</summary>
    public static bool RequirePrebuilt(IServiceProvider? services)
    {
        try
        {
            return RequirePrebuiltFromValue(services?
                .GetService<Microsoft.Extensions.Configuration.IConfiguration>()?[RequirePrebuiltConfigKey]);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// The ONE parse rule for a <see cref="RequirePrebuiltConfigKey"/> value — absent or
    /// unparseable means OFF — for a caller that already holds the configuration rather than a
    /// service provider (the release gate reads the same key to decide whether a missing bake is
    /// a cost or a hold, #3651). Two readers of one key must never disagree about what "true" is.
    /// </summary>
    /// <param name="configuredValue">The raw configuration value, or null.</param>
    public static bool RequirePrebuiltFromValue(string? configuredValue) =>
        bool.TryParse(configuredValue, out var parsed) && parsed;

    /// <summary>
    /// The NAMED refusal a require-prebuilt mesh parks a NodeType with when it would otherwise
    /// compile on a miss (the compile watcher's adopt-only gate): what is missing, for which
    /// lane, what publishes it, how to retry. One shape for the whole family — the same facts the
    /// install-lane <see cref="PrebuiltRequiredException"/> names — so an operator reads the same
    /// sentence whichever seam refused. The package is the type's partition root (the node-repo
    /// layout: <c>{Package}/{Type}</c>). Pure.
    /// </summary>
    public static string RequiredParkReason(string nodeTypePath)
    {
        var slash = nodeTypePath.IndexOf('/');
        var package = slash > 0 ? nodeTypePath[..slash] : nodeTypePath;
        return $"{RequirePrebuiltConfigKey}: NodeType '{nodeTypePath}' has no adopted assembly for "
            + $"framework {LiveFrameworkMvid}/{ReleaseArchitecture.Live}, and this mesh does not "
            + $"compile module content. Publish or rebake package '{package}' for this framework "
            + "identity and architecture, then request a release to retry (MeshWeaver#2193 §A).";
    }

    /// <summary>The keyed form of <see cref="RequiredParkReason"/> (#7355): rendered in the viewer's
    /// language, and in English exactly that sentence (<c>CompileRefusalTextTest</c> holds them equal).</summary>
    /// <param name="nodeTypePath">The refused NodeType.</param>
    public static ImmutableList<KeyedText> RequiredParkText(string nodeTypePath)
    {
        var slash = nodeTypePath.IndexOf('/');
        var package = slash > 0 ? nodeTypePath[..slash] : nodeTypePath;
        return [KeyedText.Of("compile.refusal.requirePrebuilt",
            ("configKey", RequirePrebuiltConfigKey), ("path", nodeTypePath),
            ("framework", LiveFrameworkMvid.ToString()), ("arch", ReleaseArchitecture.Live.ToString()),
            ("package", package))];
    }

    /// <summary>The keyed form of <see cref="UnknownModuleMembershipParkReason"/> (#7355).</summary>
    /// <param name="nodeTypePath">The refused NodeType.</param>
    /// <param name="incompleteDiscovery">Why the discovery did not complete (verbatim upstream text).</param>
    public static ImmutableList<KeyedText> UnknownModuleMembershipParkText(string nodeTypePath, string incompleteDiscovery)
    {
        var slash = nodeTypePath.IndexOf('/');
        var partition = slash > 0 ? nodeTypePath[..slash] : nodeTypePath;
        return [KeyedText.Of("compile.refusal.unknownMembership",
            ("path", nodeTypePath), ("partition", partition),
            ("framework", LiveFrameworkMvid.ToString()), ("arch", ReleaseArchitecture.Live.ToString()),
            ("discovery", incompleteDiscovery))];
    }

    /// <summary>The keyed form of <see cref="UntrackedPartitionParkReason"/> (#7355).</summary>
    /// <param name="nodeTypePath">The refused NodeType.</param>
    /// <param name="offered">Whether a bundle for this identity named the type and was declined.</param>
    public static ImmutableList<KeyedText> UntrackedPartitionParkText(string nodeTypePath, bool offered)
    {
        var slash = nodeTypePath.IndexOf('/');
        var partition = slash > 0 ? nodeTypePath[..slash] : nodeTypePath;
        return [KeyedText.Of(offered ? "compile.refusal.untrackedOffered" : "compile.refusal.untrackedNotOffered",
            ("path", nodeTypePath), ("partition", partition),
            ("framework", LiveFrameworkMvid.ToString()), ("arch", ReleaseArchitecture.Live.ToString()))];
    }

    /// <summary>The keyed form of <see cref="DeclaredModuleWithoutInstallRecordParkReason"/> (#7336).</summary>
    /// <param name="nodeTypePath">The refused NodeType.</param>
    /// <param name="moduleVersion">The module version the partition root declares.</param>
    public static ImmutableList<KeyedText> DeclaredModuleWithoutInstallRecordParkText(string nodeTypePath, string moduleVersion)
    {
        var slash = nodeTypePath.IndexOf('/');
        var partition = slash > 0 ? nodeTypePath[..slash] : nodeTypePath;
        return [KeyedText.Of("compile.refusal.declaredModuleNoInstallRecord",
            ("path", nodeTypePath), ("partition", partition), ("version", moduleVersion),
            ("framework", LiveFrameworkMvid.ToString()), ("arch", ReleaseArchitecture.Live.ToString()))];
    }

    /// <summary>
    /// The NAMED refusal the compile watcher parks a NodeType with when its partition root DECLARES a
    /// module version (<see cref="NodeTypeDefinition.CurrentModuleVersion"/>), the partition tracks no
    /// source on this mesh, no prebuilt bundle for this framework identity names the type, and no
    /// install record (<c>Plugins/{id}</c>) says a package was installed into the partition
    /// (MeshWeaver#7336). Such a partition is a module's leftover copy — a removal that did not
    /// finish, or an install whose record is gone — and compiling it would serve old code as if it
    /// were current. A registry-installed package HAS a record and keeps compiling locally. Pure.
    /// </summary>
    /// <param name="nodeTypePath">The refused NodeType.</param>
    /// <param name="moduleVersion">The module version the partition root declares.</param>
    public static string DeclaredModuleWithoutInstallRecordParkReason(string nodeTypePath, string moduleVersion)
    {
        var slash = nodeTypePath.IndexOf('/');
        var partition = slash > 0 ? nodeTypePath[..slash] : nodeTypePath;
        return $"Module content without an install record: partition '{partition}' declares module "
            + $"version {moduleVersion}, so NodeType '{nodeTypePath}' is a module's content, but the "
            + $"partition tracks no source on this mesh (no configured sync source), no prebuilt bundle "
            + $"for framework {LiveFrameworkMvid}/{ReleaseArchitecture.Live} names this type, and no "
            + $"install record (Plugins/…) names '{partition}'. This is a module's leftover copy, and "
            + "this mesh does not compile it — a local build would serve old code as if it were current. "
            + $"Fix: install the package into '{partition}', add a sync source for it (Partition Sync "
            + "administration), or finish removing the partition; then request a release to retry "
            + "(MeshWeaver#7336).";
    }

    /// <summary>
    /// The NAMED refusal the compile watcher parks a NodeType of UNKNOWN module membership with
    /// (MeshWeaver#6930): it never adopted a bundle, its partition tracks no source, and the
    /// prebuilt-bundle discovery did not complete (<paramref name="incompleteDiscovery"/> says why), so
    /// nobody can tell whether a module's bundle names it. Pure.
    /// </summary>
    public static string UnknownModuleMembershipParkReason(string nodeTypePath, string incompleteDiscovery)
    {
        var slash = nodeTypePath.IndexOf('/');
        var partition = slash > 0 ? nodeTypePath[..slash] : nodeTypePath;
        return $"Unknown module membership: NodeType '{nodeTypePath}' has never adopted a prebuilt "
            + $"bundle and partition '{partition}' tracks no source on this mesh (no configured sync "
            + $"source), and the prebuilt-bundle discovery for framework {LiveFrameworkMvid}/"
            + $"{ReleaseArchitecture.Live} did not complete ({incompleteDiscovery}) — so whether a "
            + "module's bundle names this type is unknown, and a module's content must never be "
            + "compiled here as if it were authored. Fix: repair or remove the unreadable bundle or "
            + $"publication, or add a sync source for '{partition}' (Partition Sync administration); "
            + "then request a release to retry (MeshWeaver#6930).";
    }

    /// <summary>
    /// The NAMED refusal the compile watcher parks (or, with a build to serve, holds) a MODULE's
    /// NodeType with when its partition tracks no source on this mesh and no prebuilt build for the
    /// current source landed (MeshWeaver#3583) — the sibling of <see cref="RequiredParkReason"/> for
    /// a mesh that CAN compile but must not compile THIS: the files of a partition nothing syncs
    /// are delivered with the package, and the package's own build is the one to serve.
    ///
    /// <para>🚨 <b>"Tracks no source" is the NORMAL state of a registry-installed package</b>
    /// (Systemorph/Memex#1317). A package that reaches an instance through the registry
    /// (install-defaults, auto-update) has no sync source by design. Its newer source routinely
    /// lands a few minutes before the bake for this framework identity, so the bundle on hand is
    /// declined on fingerprint and the type is held — and the next bundle is adopted with nobody
    /// acting (<c>HeldNodeTypeBundleRetry</c>). Measured on the public instance 2026-12-09: source
    /// 4.92 landed, 4.91.0 declined at 23:01Z, 4.92.0 adopted at 23:05Z. The text used to call this
    /// "an install's leftover copy" and lead with "add a sync source", which sent triage to ask an
    /// owner to provision or uninstall a partition that was simply mid-update. It now says what is
    /// true: held until the bundle for the current source arrives, then adopted; a person is
    /// needed only when that bundle never comes.</para>
    ///
    /// <para>Two shapes, because the finding differs: <paramref name="offered"/> means a bundle
    /// for this identity DID name the type and was declined — for ANY reason the seeder logs (a
    /// source fingerprint that disagrees with the files here, or a platform floor newer than the
    /// running build: #6930 measured the latter under the former's wording) — otherwise no bundle
    /// for this identity named it at all (the bake has not landed). Pure.</para>
    /// </summary>
    public static string UntrackedPartitionParkReason(string nodeTypePath, bool offered)
    {
        var slash = nodeTypePath.IndexOf('/');
        var partition = slash > 0 ? nodeTypePath[..slash] : nodeTypePath;
        var finding = offered
            ? $"the prebuilt bundle for framework {LiveFrameworkMvid}/{ReleaseArchitecture.Live} "
              + "names this type but was DECLINED (the 'Prebuilt assembly … DECLINED' log line "
              + "names why: usually the package's newer source arrived before its bundle, so the "
              + "source fingerprints disagree, or a platform build newer than the one running here "
              + "produced it)"
            : $"no prebuilt bundle for framework {LiveFrameworkMvid}/{ReleaseArchitecture.Live} "
              + "names this type yet";
        return $"Untracked module content: NodeType '{nodeTypePath}' is a module's content, and "
            + $"partition '{partition}' tracks no source on this mesh (no configured sync source) — "
            + "the normal state of a package installed from the registry — so this mesh serves the "
            + "package's prebuilt build rather than compiling the files it holds. "
            + $"Currently {finding}. The type is held until the bundle built from its current source "
            + "is published for this framework identity, and that bundle is then adopted with no "
            + "action needed. Only if it never arrives does this need a person: rebake and publish "
            + $"the package, or add a sync source for '{partition}' (Partition Sync administration) "
            + "if this mesh should track that source itself; then request a release to retry "
            + "(MeshWeaver#3583).";
    }

    /// <summary>
    /// Why a prebuilt assembly may NOT be adopted, or null when it may.
    ///
    /// <para>🚨 This is the whole safety argument, kept as one pure function so it can be tested
    /// without standing up a mesh. <c>FrameworkVersion</c> is the resolved framework build
    /// identity (<see cref="FrameworkBuildIdentity.FrameworkVersion"/> — surface hash / commit
    /// stamp / toolchain-anchor MVID) — and the assembly-store key carries its first eight
    /// characters. Seeding bytes built against a different framework therefore writes them under
    /// the LIVE framework's tag, where the store reports them as a usable build: the rebuild that
    /// was needed is suppressed, and the ABI mismatch surfaces as a <c>TypeLoadException</c>
    /// inside a collectible ALC at activation — no overlay, no compile error, nothing to
    /// grep.</para>
    ///
    /// <para>Declining is always safe (the caller compiles, as it does today). Adopting on faith is
    /// not. So anything short of an exact match declines — including an absent identity, which is
    /// what a producer that predates MVID recording emits.</para>
    /// </summary>
    /// <para>Public because the consuming side asks it BEFORE unpacking a downloaded bundle — the
    /// gate below is still the one that holds, but re-seeding a whole bundle only to decline every
    /// assembly individually wastes the download and buries the one reason in N identical lines.</para>
    public static string? DeclineReason(string? frameworkMvid) =>
        DeclineReason(frameworkMvid, NodeTypeCompilationHelpers.FrameworkVersion);

    /// <summary>
    /// <see cref="DeclineReason(string?)"/> against an EXPLICIT live identity — the pure core, so a
    /// test can stage a framework roll without rebuilding the framework (the same seam
    /// <c>NodeTypeBakeStatus.Classify</c> exposes for the same reason).
    /// </summary>
    public static string? DeclineReason(string? frameworkMvid, string liveFrameworkMvid) =>
        PlatformCompatibility.DeclineReason(frameworkMvid, null, null, liveFrameworkMvid, null);

    /// <summary>
    /// 🚨 THE full adoption rule for prebuilt bytes (policy <c>platform-backwards-compatibility</c>)
    /// — <see cref="PlatformCompatibility.DeclineReason(string?, string?, string?, string, string?)"/>:
    /// the produced compatibility key must equal the live one, and the running platform build must
    /// lie in the bytes' range (floor = the producing build, ceiling = open unless declared). Null
    /// when the bytes may be adopted. Pure.
    /// </summary>
    /// <param name="frameworkMvid">The compatibility key the producer recorded.</param>
    /// <param name="producerPlatformVersion">The FLOOR — the producing platform build, or null.</param>
    /// <param name="platformCeiling">The CEILING, or null (open).</param>
    /// <param name="liveFrameworkMvid">This process's compatibility key.</param>
    /// <param name="livePlatformVersion">This process's platform build, or null.</param>
    public static string? DeclineReason(
        string? frameworkMvid,
        string? producerPlatformVersion,
        string? platformCeiling,
        string liveFrameworkMvid,
        string? livePlatformVersion) =>
        PlatformCompatibility.DeclineReason(
            frameworkMvid, producerPlatformVersion, platformCeiling, liveFrameworkMvid, livePlatformVersion);

    /// <summary>The four-argument form B's ladder test writes against — the range with an open
    /// ceiling.</summary>
    /// <param name="frameworkMvid">The compatibility key the producer recorded.</param>
    /// <param name="producerPlatformVersion">The FLOOR — the producing platform build, or null.</param>
    /// <param name="liveFrameworkMvid">This process's compatibility key.</param>
    /// <param name="livePlatformVersion">This process's platform build, or null.</param>
    public static string? DeclineReason(
        string? frameworkMvid, string? producerPlatformVersion, string liveFrameworkMvid, string? livePlatformVersion) =>
        PlatformCompatibility.DeclineReason(
            frameworkMvid, producerPlatformVersion, null, liveFrameworkMvid, livePlatformVersion);

    /// <summary>
    /// The LIVE framework identity a producer must record beside its bytes — the resolved
    /// framework build identity (<see cref="FrameworkBuildIdentity.FrameworkVersion"/>), exactly
    /// as <see cref="DeclineReason(string?)"/> compares it. The one public reading of this
    /// identity, so a producer (the CI bake, the registry bundle lane) and the consuming gate can
    /// never disagree about what "the framework identity" is.
    /// </summary>
    public static string LiveFrameworkMvid => NodeTypeCompilationHelpers.FrameworkVersion;

    /// <summary>
    /// This process's platform BUILD (<c>PlatformBuildInfo.PlatformVersion</c>, build metadata
    /// stripped), or null when unknown — the FLOOR a producer stamps beside its bytes
    /// (<c>producerPlatformVersion</c> / <see cref="NodeTypeDefinition.CompiledPlatformVersion"/>)
    /// and the running side of the floor/ceiling comparison (policy
    /// <c>platform-backwards-compatibility</c>).
    /// </summary>
    public static string? LivePlatformVersion => NodeTypeCompilationHelpers.LivePlatformVersion;

    /// <summary>
    /// Degradation warning from the live identity's resolution (a torn or unusable surface
    /// manifest fell back to the stamp/MVID layer — see
    /// <see cref="FrameworkBuildIdentity.ResolveProcessIdentityWithDiagnostics"/>), or null on
    /// the happy path. Public beside <see cref="LiveFrameworkMvid"/> so the process that
    /// announces the identity (the pre-warmer) can announce the degradation with it.
    /// </summary>
    public static string? LiveFrameworkIdentityWarning => NodeTypeCompilationHelpers.FrameworkVersionWarning;

    /// <summary>
    /// Whether adopting this bundle entry would CHANGE ANYTHING — i.e. whether the NodeType's own
    /// record already names exactly the build the seed would stamp, with the bytes still behind it.
    ///
    /// <para>🚨 The counterpart to <see cref="DeclineReason(string?)"/>, and the reason both are
    /// public: <c>DeclineReason</c> answers "must we NOT adopt", this answers "need we adopt at
    /// all". Without it every boot re-adopts every bundle entry it holds — and adoption is not
    /// cheap bookkeeping: <see cref="Seed(IMessageHub, string, byte[], byte[], string, ILogger, IReadOnlyDictionary{string, string}, string)"/> opens the type's own mesh-node stream (which ACTIVATES
    /// its per-node hub), re-uploads the assembly bytes to the shared store, and writes the node.
    /// Measured on memex-cloud 2026-08-17, that was 43 hub activations, 43 uploads and 43 writes —
    /// <b>13.5 s of a 101 s boot</b> — establishing that nothing had changed since the previous pod
    /// did exactly the same thing. Framework identity is an API-SURFACE hash, deliberately stable
    /// across internal-only merges, so the overwhelmingly common roll finds its own bytes already
    /// on the share.</para>
    ///
    /// <para><b>Pure, and level-triggered on the store.</b> The caller resolves
    /// <paramref name="storeHasBytes"/> by probing the store at the record's
    /// <see cref="NodeTypeDefinition.LastCompiledVersion"/> and passes the answer in, so this
    /// function does no I/O. That split is the same one <see cref="NodeTypeBakeStatus.Classify"/>
    /// makes, for the same reason: a record can claim a build whose bytes were cleared, remounted
    /// or restored away from under it (<see cref="BakeState.BytesMissing"/>), and a skip decided on
    /// the record alone would leave that type permanently unbuilt. Record AND bytes ⇒ skip;
    /// anything else ⇒ seed.</para>
    ///
    /// <para><b>"Already built" is NOT re-decided here.</b> It delegates to
    /// <see cref="NodeTypeBakeStatus.Classify"/> — the one definition of that in the framework, and
    /// the very function the pre-warmer's store probe applies to this same type moments later. A
    /// second, hand-rolled notion of "current" beside it would be a rule that can drift from the
    /// one that actually decides whether anything gets compiled, and the two disagreeing is how a
    /// type gets skipped by the seeder AND skipped by the bake. So the contract is exactly: <b>skip
    /// precisely what the bake would call <see cref="BakeState.Baked"/></b>.</para>
    ///
    /// <para>🚨 Note in particular what this does NOT compare: the NodeType MeshNode's CURRENT
    /// version. <see cref="Seed(IMessageHub, string, byte[], byte[], string, ILogger, IReadOnlyDictionary{string, string}, string)"/> uploads and stamps the version it read BEFORE its own write, and
    /// that write bumps the node — so after any adoption <c>LastCompiledVersion</c> is permanently
    /// one behind <c>node.Version</c>, and a naive equality check is unsatisfiable. That mismatch
    /// is also why today's unconditional re-adoption uploads the SAME bytes under a NEW store key
    /// every boot: the assembly cache grows a fresh generation per pod start with nothing ever
    /// reading the old ones. Whether a build is stale with respect to its SOURCES is
    /// <c>CompiledSources</c>/<c>CurrentSourceVersions</c>'s question, answered by the compile
    /// watcher, and it is deliberately not re-asked here.</para>
    ///
    /// <para>The one conjunct this adds on top of the bake's own verdict is the bundle's DEPENDENCY
    /// RECORD (#1707 slice 2): an entry whose record differs from the stamped one would REPLACE
    /// that stamp, so it is a real change and must not be mistaken for a no-op. A legacy bundle
    /// carrying no record stamps none, and therefore cannot change one either.</para>
    /// </summary>
    /// <param name="definition">The NodeType's persisted definition.</param>
    /// <param name="storeHasBytes">Whether the assembly store resolved bytes for this type's
    /// <see cref="NodeTypeDefinition.LastCompiledVersion"/> — the caller's already-resolved probe,
    /// so this function never does I/O.</param>
    /// <param name="bundleDependencies">The bundle entry's dependency record, or null for a
    /// legacy bundle.</param>
    /// <param name="liveFrameworkMvid">Framework identity to compare against; defaults to the live
    /// one. Injected so a test can stage a framework roll without rebuilding the framework — the
    /// same seam <see cref="DeclineReason(string?, string)"/> exposes.</param>
    /// <param name="liveDependencyIdOf">Live dependency-id resolver, passed through to
    /// <see cref="NodeTypeBakeStatus.Classify"/>.</param>
    /// <param name="liveToolchainId">Live toolchain id, passed through to
    /// <see cref="NodeTypeBakeStatus.Classify"/>.</param>
    public static bool IsAlreadyAdopted(
        NodeTypeDefinition definition,
        bool storeHasBytes,
        IReadOnlyDictionary<string, string>? bundleDependencies,
        string? liveFrameworkMvid = null,
        Func<string, string?>? liveDependencyIdOf = null,
        string? liveToolchainId = null)
    {
        ArgumentNullException.ThrowIfNull(definition);

        return StampWouldMatch(definition.CompiledDependencies, bundleDependencies)
            && NodeTypeBakeStatus.Classify(
                definition,
                storeHasBytes,
                liveFrameworkMvid ?? LiveFrameworkMvid,
                liveDependencyIdOf,
                liveToolchainId) is BakeState.Baked;
    }

    /// <summary>
    /// Whether re-stamping <paramref name="bundle"/> would leave <paramref name="stamped"/>
    /// unchanged. A legacy bundle (null) stamps nothing, so it always would.
    /// </summary>
    private static bool StampWouldMatch(
        IReadOnlyDictionary<string, string>? stamped,
        IReadOnlyDictionary<string, string>? bundle)
    {
        if (bundle is null)
            return true;
        if (stamped is null || stamped.Count != bundle.Count)
            return false;
        foreach (var (key, value) in bundle)
            if (!stamped.TryGetValue(key, out var current)
                || !string.Equals(current, value, StringComparison.Ordinal))
                return false;
        return true;
    }

    /// <summary>
    /// What one <see cref="SeedDetailed(IMessageHub, string, byte[], byte[], string, ILogger, IReadOnlyDictionary{string, string}, string, string)"/> call did — the bool surface of
    /// <see cref="Seed(IMessageHub, string, byte[], byte[], string, ILogger, IReadOnlyDictionary{string, string}, string)"/>
    /// collapses everything but <see cref="Adopted"/> to <c>false</c>; a sweep that has to say WHY
    /// a type was not covered (and hand a stale-source decline to the sync reconciler) reads this.
    /// </summary>
    public enum SeedOutcome
    {
        /// <summary>The bytes were adopted and stamped.</summary>
        Adopted = 1,

        /// <summary>Declined on framework identity (not this platform's bytes).</summary>
        DeclinedIdentity = 2,

        /// <summary>Declined on the per-type dependency record.</summary>
        DeclinedDependencies = 3,

        /// <summary>Declined because the producer's source fingerprint disagrees with the live
        /// sources (#2813), and the live build's coordinates still resolve on this process.</summary>
        DeclinedStaleSources = 4,

        /// <summary>Declined on stale sources AND the live build's coordinates did NOT resolve on
        /// this process, so a fresh compile of the live source was dispatched (2026-09-08).</summary>
        DeclinedStaleSourcesCompileDispatched = 5,

        /// <summary>Declined on stale sources, the live build does not resolve here, and this mesh
        /// does not compile module content — nothing this process does will serve the type.</summary>
        DeclinedStaleSourcesUnservable = 6,

        /// <summary>Nothing was written for another reason (a leaving hub, a node that is not a
        /// NodeType, a write that no-opped).</summary>
        NotSeeded = 7,

        /// <summary>The bundle's fingerprint disagrees with the live sources, NO build resolved on
        /// this process, this mesh will not compile the type, and the versions are compatible —
        /// so the bytes were adopted anyway as the LAST build this mesh holds
        /// (<see cref="BuildProvenance.StaleAdopted"/>, MeshWeaver#3583). Serving over dead.</summary>
        AdoptedStale = 8,

        /// <summary>NOTHING was uploaded or written, because the record ALREADY serves a build this
        /// bundle must not replace (MeshWeaver#6038): the very same bytes under the very same
        /// stamp, or a build verified against the live source that these bytes cannot improve on.
        /// The type IS covered — a caller counts it exactly as it counts <see cref="Adopted"/> —
        /// but the shared record, the assembly store and the node's version are left untouched.
        /// See <see cref="StandingBuildKept"/>.</summary>
        AlreadyServed = 9,

        /// <summary>Declined because the bytes call a platform type or member this process does not
        /// carry — MEASURED over the assembly before anything was written (MeshWeaver#10011). Never
        /// returned by the seeder itself: the adoption lane that ran the link check reports it.</summary>
        DeclinedUnlinkable = 10,

        /// <summary>Declined because the record already carries the owner's refusal of exactly this
        /// offer, by module version (<see cref="OwnerAlreadyRefused"/>, MeshWeaver#10087). Nothing was
        /// uploaded or written.</summary>
        DeclinedAlreadyRefused = 11,
    }

    /// <summary>
    /// Whether <paramref name="outcome"/> leaves the type with a usable build on this process, so
    /// NO replacement compile is owed — the bundle's bytes were adopted (<see cref="SeedOutcome.Adopted"/>,
    /// <see cref="SeedOutcome.AdoptedStale"/>), or the standing build was kept
    /// (<see cref="SeedOutcome.AlreadyServed"/>), which may be a LOCAL compile rather than prebuilt
    /// bytes. It does not say the bundle was adopted; read the outcome itself for that. The one
    /// reading every caller of <see cref="SeedDetailed(IMessageHub, string, byte[], byte[], string, ILogger, IReadOnlyDictionary{string, string}, string, string)"/>
    /// that only needs "covered or not" applies, so a new covered outcome cannot be counted as a
    /// miss (and compiled over) by a caller that enumerated the old ones.
    /// </summary>
    /// <param name="outcome">The seed's outcome.</param>
    public static bool IsCovered(SeedOutcome outcome)
        => outcome is SeedOutcome.Adopted or SeedOutcome.AdoptedStale or SeedOutcome.AlreadyServed;

    /// <summary>
    /// 🚨 MeshWeaver#6038 — why an adoption that has passed every gate must STILL write nothing,
    /// or <c>null</c> when the write should go ahead. Pure: the caller resolves
    /// <paramref name="storeHasBytes"/> by probing the store at the record's
    /// <see cref="NodeTypeDefinition.LastCompiledVersion"/>.
    ///
    /// <para><b>The defect this closes.</b> The seed is an unconditional REPLACE: it uploads the
    /// bundle's bytes under the node's CURRENT version and stamps the record, and the owner then
    /// fulfils the source stamp — two versions per adoption, plus a fresh store generation, even
    /// when the record already named exactly those bytes. Measured on memex.systemorph.com
    /// (2026-10-08, <c>Feedback/Feedback</c> v323389–v323396): the same legacy bundle (module
    /// 1.2.0, MVID 97cc…) re-stamped at 15:11 and again at 15:23 over its own stamp, and a second
    /// bundle (module 1.6.8, fingerprint-verified against the live source) and the legacy one
    /// replaced EACH OTHER every few minutes — each writer's "would my stamp change the record"
    /// check is true by construction while the other one's stamp is in place, so two bundles for
    /// one type ping-pong forever. That is the version churn (~323k versions on one node).</para>
    ///
    /// <para><b>The rule.</b> Only a record whose build is USABLE HERE can be kept — anything
    /// <see cref="NodeTypeBakeStatus.Classify"/> does not call <see cref="BakeState.Baked"/>
    /// (bytes missing on this process, a framework or dependency roll, a failed compile) is
    /// replaced exactly as before. Over a usable build:</para>
    /// <list type="number">
    /// <item>The same bytes (MVID) under the same stamp — dependency record, module version,
    /// source fingerprint — are already served: writing them again changes nothing but the
    /// version.</item>
    /// <item>A build VERIFIED against the live source (adopted with a fingerprint equal to the
    /// live one, or compiled here from exactly the live source versions) is never replaced by
    /// bytes the owner could not verify (no fingerprint, or a different one). A standing ADOPTED
    /// verified build is also not replaced by a bundle of the same source that is not of a strictly
    /// NEWER module version. Replacing proven bytes with unprovable ones is a strict loss, and
    /// between two equally proven adoptions the standing one wins — which is what makes two writers
    /// converge instead of alternating. (A verified bundle of the live source still replaces a LOCAL
    /// compile of it: that is the ordinary one-time adoption, and a compile only follows a source
    /// move, so it cannot alternate.)</item>
    /// </list>
    /// </summary>
    /// <param name="observed">The owner's current definition.</param>
    /// <param name="storeHasBytes">Whether the store resolves bytes at the record's
    /// <see cref="NodeTypeDefinition.LastCompiledVersion"/> on this process.</param>
    /// <param name="incomingMvid">The bundle bytes' MVID (<see cref="ServedBuildIdentity.OfBytes"/>).</param>
    /// <param name="dependencies">The dependency record the seed would stamp.</param>
    /// <param name="sourceFingerprint">The producer's source fingerprint, or null (legacy).</param>
    /// <param name="moduleVersion">The bundle's module version, or null.</param>
    /// <param name="liveFrameworkMvid">Framework identity to classify against; defaults to the live one.</param>
    /// <param name="liveDependencyIdOf">Live dependency-id resolver for <see cref="NodeTypeBakeStatus.Classify"/>.</param>
    /// <param name="liveToolchainId">Live toolchain id for <see cref="NodeTypeBakeStatus.Classify"/>.</param>
    public static string? StandingBuildKept(
        NodeTypeDefinition observed,
        bool storeHasBytes,
        string? incomingMvid,
        IReadOnlyDictionary<string, string>? dependencies,
        string? sourceFingerprint,
        string? moduleVersion,
        string? liveFrameworkMvid = null,
        Func<string, string?>? liveDependencyIdOf = null,
        string? liveToolchainId = null)
        => JudgeStandingBuild(
                observed, storeHasBytes, incomingMvid, dependencies, sourceFingerprint, moduleVersion,
                liveFrameworkMvid, liveDependencyIdOf, liveToolchainId)
            .Reason;

    /// <summary>What <see cref="StandingBuildKept"/> decided, with WHICH kind of keep it was:
    /// <see cref="StandingBuildJudgement.Refused"/> is true when the held build OUTRANKS the
    /// bundle (<see cref="HeldBuildOutranks"/>), which the seeder says at Information; false for
    /// the no-op re-stamp keeps (#6038), said at Debug. One judgement, so the log level can never
    /// be re-derived from a reason string.</summary>
    internal readonly record struct StandingBuildJudgement(string? Reason, bool Refused);

    /// <summary><see cref="StandingBuildKept"/> as a structured judgement.</summary>
    internal static StandingBuildJudgement JudgeStandingBuild(
        NodeTypeDefinition observed,
        bool storeHasBytes,
        string? incomingMvid,
        IReadOnlyDictionary<string, string>? dependencies,
        string? sourceFingerprint,
        string? moduleVersion,
        string? liveFrameworkMvid = null,
        Func<string, string?>? liveDependencyIdOf = null,
        string? liveToolchainId = null)
    {
        ArgumentNullException.ThrowIfNull(observed);
        var reason = JudgeStandingBuildReason(
            observed, storeHasBytes, incomingMvid, dependencies, sourceFingerprint, moduleVersion,
            liveFrameworkMvid, liveDependencyIdOf, liveToolchainId, out var refused);
        return new StandingBuildJudgement(reason, refused);
    }

    private static string? JudgeStandingBuildReason(
        NodeTypeDefinition observed,
        bool storeHasBytes,
        string? incomingMvid,
        IReadOnlyDictionary<string, string>? dependencies,
        string? sourceFingerprint,
        string? moduleVersion,
        string? liveFrameworkMvid,
        Func<string, string?>? liveDependencyIdOf,
        string? liveToolchainId,
        out bool refused)
    {
        refused = false;

        if (NodeTypeBakeStatus.Classify(
                observed, storeHasBytes, liveFrameworkMvid ?? LiveFrameworkMvid,
                liveDependencyIdOf, liveToolchainId) is not BakeState.Baked)
            return null;

        // 🚨 The held build OUTRANKS the bundle: a downgrade, a legacy bundle over a fingerprinted
        // build, or a StaleAdopted hold the bundle does not lift. Asked before the #4413 settled
        // check: it is a verdict about the BYTES, and older bytes never settle a record, whatever
        // its status says. The same bytes are left to the rules below (a re-stamp of what serves).
        if (!(incomingMvid is { Length: > 0 }
              && string.Equals(incomingMvid, observed.LatestAssemblyMvid, StringComparison.Ordinal))
            && HeldBuildOutranks(observed, sourceFingerprint, moduleVersion) is { } outranked)
        {
            refused = true;
            return outranked;
        }

        // #4413 — a no-op KEEP (the rules below) means settled: only an Ok record is (see
        // ComboGateWiring). That holds for the re-stamp keeps only. A REFUSAL above is returned
        // whatever the status, on purpose: older or unprovable bytes never settle a record, and a
        // Pending record is left to the compile its own driver dispatched. The one caller
        // (SeedObserved) treats either as "nothing written", which is all a keep promises.
        if (observed.CompilationStatus is not CompilationStatus.Ok)
            return null;

        if (incomingMvid is { Length: > 0 }
            && string.Equals(incomingMvid, observed.LatestAssemblyMvid, StringComparison.Ordinal)
            && StampWouldMatch(observed.CompiledDependencies, dependencies)
            && string.Equals(moduleVersion, observed.AdoptedModuleVersion, StringComparison.Ordinal)
            && string.Equals(sourceFingerprint, observed.AdoptedSourceFingerprint, StringComparison.Ordinal))
            return $"the record already serves these exact bytes (MVID {incomingMvid}) under the "
                + "same stamp — writing them again would change nothing but the node's version";

        if (!IsVerifiedAgainstLiveSource(observed))
            return null;

        if (sourceFingerprint is not { Length: > 0 })
            return $"the standing build is verified against the live source ({Describe(observed)}) "
                + $"and this bundle (module {ModuleVersionCompatibility.Display(moduleVersion)}) "
                + "carries no source fingerprint, so the owner could not verify it — replacing "
                + "proven bytes with unprovable ones is a strict loss";

        if (!string.Equals(sourceFingerprint, observed.CurrentSourceFingerprint, StringComparison.Ordinal))
            return $"the standing build is verified against the live source ({Describe(observed)}) "
                + $"and this bundle was built from different source ({sourceFingerprint})";

        // A fingerprint-verified bundle of the live source may still replace a LOCAL compile of it:
        // that is the ordinary "a prebuilt for this identity landed" adoption, it happens once (a
        // compile only follows a source move), and it cannot alternate.
        if (observed.BuildProvenance is BuildProvenance.Compiled)
            return null;

        if (!IsStrictlyNewer(moduleVersion, observed.AdoptedModuleVersion))
            return $"the standing build is verified against the same live source ({Describe(observed)}) "
                + $"and this bundle's module version {ModuleVersionCompatibility.Display(moduleVersion)} "
                + $"is not newer than the standing "
                + $"{ModuleVersionCompatibility.Display(observed.AdoptedModuleVersion)} — the standing build wins";

        return null;
    }

    /// <summary>
    /// 🚨 Why the build a record HOLDS outranks an incoming bundle, whatever the record's status, or
    /// <c>null</c> when it does not. Pure; <see cref="StandingBuildKept"/> asks it once the held
    /// build is known to be usable on this process.
    ///
    /// <para><b>The defect this closes.</b> Measured on a client test instance (2026-11-29, an
    /// underwriting NodeType): one record version adopted the 4.4.0 bundle (fingerprinted); the next
    /// went <see cref="BuildProvenance.StaleAdopted"/> when an installed dependency's sources moved
    /// the live fingerprint, holding and serving 4.4.0 correctly; 23 s later the record was
    /// overwritten by an OLDER, fingerprint-less 4.3.0 bundle, which the owner then stamped
    /// <see cref="BuildProvenance.AdoptedUnverified"/>. The instance served pre-4.4.0 code while the
    /// record's current module version read 4.4.0. The #6038 rules protected only a build VERIFIED
    /// against the live source, and a stale-but-serving hold is by definition not one.</para>
    ///
    /// <list type="number">
    /// <item><b>Never downgrade.</b> A bundle of a strictly LOWER module version than the held
    /// build's is refused. Unknown on either side is not lower.</item>
    /// <item><b>A legacy bundle never replaces a fingerprinted build.</b> When the held build was
    /// adopted with a source fingerprint (<see cref="BuildProvenance.AdoptedVerified"/> or
    /// <see cref="BuildProvenance.StaleAdopted"/>), a bundle carrying none is refused: the owner
    /// could judge the held bytes and cannot judge these.</item>
    /// <item><b>A StaleAdopted hold keeps serving until it is LIFTED</b>, by a bundle whose
    /// fingerprint equals the live one AND whose module version is known and not lower than the
    /// held build's. Anything else is refused; the hold's own notice already says a bundle for the
    /// running identity is awaited.</item>
    /// </list>
    /// </summary>
    /// <param name="observed">The owner's current definition (its build usable here).</param>
    /// <param name="sourceFingerprint">The bundle's source fingerprint, or null (legacy).</param>
    /// <param name="moduleVersion">The bundle's module version, or null.</param>
    public static string? HeldBuildOutranks(
        NodeTypeDefinition observed,
        string? sourceFingerprint,
        string? moduleVersion)
    {
        ArgumentNullException.ThrowIfNull(observed);
        var held = HeldModuleVersion(observed);

        if (IsStrictlyNewer(held, moduleVersion))
            return $"the held build is module {ModuleVersionCompatibility.Display(held)} "
                + $"({observed.BuildProvenance}) and this bundle is the OLDER module "
                + $"{ModuleVersionCompatibility.Display(moduleVersion)}; a bundle never downgrades "
                + "the build a record holds";

        var heldIsFingerprinted = observed.AdoptedSourceFingerprint is { Length: > 0 }
            && observed.BuildProvenance is BuildProvenance.AdoptedVerified or BuildProvenance.StaleAdopted;
        if (heldIsFingerprinted && sourceFingerprint is not { Length: > 0 })
            return $"the held build is module {ModuleVersionCompatibility.Display(held)} adopted with "
                + $"source fingerprint {observed.AdoptedSourceFingerprint} ({observed.BuildProvenance}) "
                + $"and this bundle (module {ModuleVersionCompatibility.Display(moduleVersion)}) carries "
                + "no fingerprint; a legacy bundle never replaces a fingerprinted build";

        if (observed.BuildProvenance is BuildProvenance.StaleAdopted)
        {
            var matchesLive = sourceFingerprint is { Length: > 0 }
                && string.Equals(sourceFingerprint, observed.CurrentSourceFingerprint, StringComparison.Ordinal);
            var notLower = held is null
                || (CoreOf(moduleVersion) is { } incoming && CoreOf(held) is { } standing && incoming >= standing);
            if (!matchesLive || !notLower)
                return $"the record holds a StaleAdopted build (module {ModuleVersionCompatibility.Display(held)}) "
                    + $"and this bundle (module {ModuleVersionCompatibility.Display(moduleVersion)}, fingerprint "
                    + $"{sourceFingerprint ?? "(none)"}) does not lift the hold: that takes a bundle whose "
                    + $"fingerprint equals the live {observed.CurrentSourceFingerprint ?? "(none)"} at a module "
                    + "version not lower than the held one";
        }

        return null;
    }

    /// <summary>The module version of the build a record HOLDS, for the no-downgrade rule:
    /// <see cref="ModuleVersionOfBuild"/>, else, for a <see cref="BuildProvenance.StaleAdopted"/>
    /// record written before the built-version pair, its <see cref="NodeTypeDefinition.AdoptedModuleVersion"/>.
    /// That fallback is a LOWER bound: a hold relabels either the adopted bytes or a later local
    /// compile of newer source, so refusing a bundle below it never refuses an upgrade.</summary>
    internal static string? HeldModuleVersion(NodeTypeDefinition d)
        => ModuleVersionOfBuild(d)
           ?? (d.BuildProvenance is BuildProvenance.StaleAdopted ? d.AdoptedModuleVersion : null);

    /// <summary>
    /// 🚨 MeshWeaver#6831 — the module version the build a record NAMES was built at, as far as the
    /// record can say; <c>null</c> when it cannot. This is what a registry states for the bytes it
    /// serves from its own lane, instead of the version the package is advertised at.
    ///
    /// <list type="table">
    ///   <item><term>the record names a version for THESE bytes</term><description>
    ///     <see cref="NodeTypeDefinition.BuiltModuleVersion"/>, when its
    ///     <see cref="NodeTypeDefinition.BuiltModuleVersionMvid"/> is the
    ///     <see cref="NodeTypeDefinition.LatestAssemblyMvid"/> — written by the adoption or the
    ///     compile that produced the bytes, so neither a delivery hold (which relabels a compiled
    ///     build <c>StaleAdopted</c> without touching it) nor an <c>@@</c>-include-only edit (which
    ///     moves <see cref="NodeTypeDefinition.CurrentModuleVersion"/> without making the type
    ///     dirty) can relabel them.</description></item>
    ///   <item><term>a record written before that pair, adopted and judged (verified or
    ///     unverified)</term><description><see cref="NodeTypeDefinition.AdoptedModuleVersion"/>:
    ///     only an adoption makes a record either, and a local compile makes it
    ///     <see cref="BuildProvenance.Compiled"/>, so those bytes ARE the adopted bundle's.</description></item>
    ///   <item><term>anything else</term><description><c>null</c> — unknown. A historical compiled,
    ///     stale or refused record cannot say which build it holds: <c>AdoptedModuleVersion</c>
    ///     survives a local compile, and <c>CurrentModuleVersion</c> follows the source, not the
    ///     bytes.</description></item>
    /// </list>
    ///
    /// <para>Measured on two portals (2026-10-12): the registry advertised <c>Personal</c> at 1.1.1
    /// while every <c>Personal/PersonalApp</c> record served the 1.0.1 build (one MVID on both
    /// instances; 1.1.1's only bake was cancelled), and the consumer stamped
    /// <c>adoptedModuleVersion: 1.1.1</c> on 1.0.1 bytes, because the own-lane serve labelled every
    /// assembly with the package version.</para>
    /// </summary>
    /// <param name="def">The record whose build is being served.</param>
    public static string? ModuleVersionOfBuild(NodeTypeDefinition def)
    {
        ArgumentNullException.ThrowIfNull(def);
        if (def.BuiltModuleVersionMvid is not null
            && string.Equals(def.BuiltModuleVersionMvid, def.LatestAssemblyMvid, StringComparison.Ordinal))
            return def.BuiltModuleVersion;
        return def.BuiltModuleVersionMvid is null
               && def.BuildProvenance is BuildProvenance.AdoptedVerified or BuildProvenance.AdoptedUnverified
            ? def.AdoptedModuleVersion
            : null;
    }

    /// <summary>
    /// 🚨 MeshWeaver#9409 — the fingerprint of the source the build a record NAMES was built from,
    /// or <c>null</c> when the record cannot prove one: the fingerprint counterpart of
    /// <see cref="ModuleVersionOfBuild"/>, and what a registry states for the bytes it serves.
    ///
    /// <list type="bullet">
    ///   <item><b>A record that keyed a fingerprint to its bytes</b> (a compile's own measurement, or
    ///     the producer's statement an adoption carried) —
    ///     <see cref="NodeTypeDefinition.BuiltSourceFingerprint"/>, while its
    ///     <see cref="NodeTypeDefinition.BuiltSourceFingerprintMvid"/> is the
    ///     <see cref="NodeTypeDefinition.LatestAssemblyMvid"/>, else unknown. A delivery hold relabels
    ///     the provenance and not the bytes, so it does not change the answer.</item>
    ///   <item><b>A record written before that pair, adopted and verified</b> —
    ///     <see cref="NodeTypeDefinition.AdoptedSourceFingerprint"/> (#9542), unless its version pair
    ///     shows that the bytes are no longer the adopted ones: a resolve that compiled locally keeps
    ///     the adopted provenance and records the version as unknown.</item>
    ///   <item><b>Anything else</b> — <c>null</c>. <see cref="NodeTypeDefinition.CurrentSourceFingerprint"/>
    ///     is never used: it follows the live source, and a consumer adopts on equality, so a
    ///     guess would be worse than no answer.</item>
    /// </list>
    /// </summary>
    /// <param name="def">The record whose build is being served.</param>
    public static string? SourceFingerprintOfBuild(NodeTypeDefinition def)
    {
        ArgumentNullException.ThrowIfNull(def);
        if (def.BuiltSourceFingerprintMvid is { } measuredFor)
            return string.Equals(measuredFor, def.LatestAssemblyMvid, StringComparison.Ordinal)
                   && def.BuiltSourceFingerprint is { Length: > 0 } built
                ? built
                : null;
        return def.BuildProvenance is BuildProvenance.AdoptedVerified
               && def.AdoptedSourceFingerprint is { Length: > 0 } adopted
               && (def.BuiltModuleVersionMvid is null
                   || (string.Equals(def.BuiltModuleVersionMvid, def.LatestAssemblyMvid, StringComparison.Ordinal)
                       && string.Equals(def.BuiltModuleVersion, def.AdoptedModuleVersion, StringComparison.Ordinal)))
            ? adopted
            : null;
    }

    /// <summary>Whether the record's build is PROVEN to correspond to the live source: adopted with
    /// a fingerprint equal to the live one, or compiled here from exactly the live source
    /// versions.</summary>
    private static bool IsVerifiedAgainstLiveSource(NodeTypeDefinition d) => d.BuildProvenance switch
    {
        BuildProvenance.AdoptedVerified =>
            d.AdoptedSourceFingerprint is { Length: > 0 } adopted
            && string.Equals(adopted, d.CurrentSourceFingerprint, StringComparison.Ordinal),
        BuildProvenance.Compiled =>
            d.CompiledSources is { Count: > 0 } compiled
            && d.CurrentSourceVersions is { } live
            && compiled.Count == live.Count
            && compiled.All(kv => live.TryGetValue(kv.Key, out var v) && v == kv.Value),
        _ => false,
    };

    private static string Describe(NodeTypeDefinition d)
        => d.BuildProvenance is BuildProvenance.Compiled
            ? "compiled here"
            : $"adopted, module {ModuleVersionCompatibility.Display(d.AdoptedModuleVersion)}, "
              + $"fingerprint {d.AdoptedSourceFingerprint}";

    /// <summary>Whether <paramref name="candidate"/> is a strictly newer release than
    /// <paramref name="standing"/>, compared on the numeric core (prerelease and build metadata
    /// ignored). Unknown on either side is NOT newer — an unprovable claim never displaces a
    /// standing build.</summary>
    internal static bool IsStrictlyNewer(string? candidate, string? standing)
        => CoreOf(candidate) is { } c && CoreOf(standing) is { } s && c > s;

    private static Version? CoreOf(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return null;
        var core = version.Split('-', '+')[0];
        return Version.TryParse(core.Count(ch => ch == '.') == 0 ? core + ".0" : core, out var parsed)
            ? parsed
            : null;
    }

    /// <summary>
    /// Seeds <paramref name="assemblyBytes"/> as the build for <paramref name="nodeTypePath"/>,
    /// carrying the producer's source fingerprint so the OWNER can check the adoption (#2813).
    ///
    /// <para>Cold: the write runs on Subscribe. Emits <c>true</c> when no compile is owed — the
    /// assembly was adopted, or the standing build was kept because the bundle could not improve on
    /// it (<see cref="SeedOutcome.AlreadyServed"/>, MeshWeaver#6038, which writes nothing) — and
    /// <c>false</c> when it was declined — a decline is not an error, it is the caller's signal to
    /// compile normally. <see cref="SeedDetailed(IMessageHub, string, byte[], byte[], string, ILogger, IReadOnlyDictionary{string, string}, string, string)"/> is the same call answering WHICH decline.</para>
    /// </summary>
    /// <param name="hub">The calling hub.</param>
    /// <param name="nodeTypePath">Mesh path of the NodeType this assembly implements.</param>
    /// <param name="assemblyBytes">The compiled assembly.</param>
    /// <param name="pdbBytes">Symbols, when the assembly does not embed them.</param>
    /// <param name="frameworkMvid">The framework build identity the bytes were compiled against.</param>
    /// <param name="logger">Diagnostics.</param>
    /// <param name="dependencies">The producer's per-type dependency record, or <c>null</c>.</param>
    /// <param name="sourceFingerprint">The producer's source fingerprint, or <c>null</c>.</param>
    public static IObservable<bool> Seed(
        IMessageHub hub,
        string nodeTypePath,
        byte[] assemblyBytes,
        byte[]? pdbBytes,
        string? frameworkMvid,
        ILogger? logger,
        IReadOnlyDictionary<string, string>? dependencies,
        string? sourceFingerprint)
        => Seed(hub, nodeTypePath, assemblyBytes, pdbBytes, frameworkMvid, logger, dependencies,
            sourceFingerprint, moduleVersion: null);

    /// <summary>
    /// <see cref="Seed(IMessageHub, string, byte[], byte[], string, ILogger, IReadOnlyDictionary{string, string}, string)"/>
    /// carrying the bundle's MODULE VERSION as well (MeshWeaver#3583) — the manifest's released
    /// SemVer, stamped as <see cref="NodeTypeDefinition.AdoptedModuleVersion"/> so the owner can
    /// judge a later source move by version compatibility rather than by fingerprint equality.
    /// <c>true</c> for an adoption of either kind (verified-later or stale-but-serving) and for a
    /// kept standing build (<see cref="SeedOutcome.AlreadyServed"/>) — i.e. whenever no compile is
    /// owed (<see cref="IsCovered"/>).
    /// </summary>
    public static IObservable<bool> Seed(
        IMessageHub hub,
        string nodeTypePath,
        byte[] assemblyBytes,
        byte[]? pdbBytes,
        string? frameworkMvid,
        ILogger? logger,
        IReadOnlyDictionary<string, string>? dependencies,
        string? sourceFingerprint,
        string? moduleVersion)
        => Seed(hub, nodeTypePath, assemblyBytes, pdbBytes, frameworkMvid, logger, dependencies,
            sourceFingerprint, moduleVersion, sourcePaths: null);

    /// <summary>
    /// <see cref="Seed(IMessageHub, string, byte[], byte[], string, ILogger, IReadOnlyDictionary{string, string}, string, string)"/>
    /// carrying the bundle's source PATHS as well (MeshWeaver#4280) — see the
    /// <c>SeedDetailed</c> overload of the same arity.
    /// </summary>
    public static IObservable<bool> Seed(
        IMessageHub hub,
        string nodeTypePath,
        byte[] assemblyBytes,
        byte[]? pdbBytes,
        string? frameworkMvid,
        ILogger? logger,
        IReadOnlyDictionary<string, string>? dependencies,
        string? sourceFingerprint,
        string? moduleVersion,
        IReadOnlyList<string>? sourcePaths)
        => Seed(hub, nodeTypePath, assemblyBytes, pdbBytes, frameworkMvid, logger, dependencies,
            sourceFingerprint, moduleVersion, sourcePaths, sourceIncludes: null);

    /// <summary>
    /// <see cref="Seed(IMessageHub, string, byte[], byte[], string, ILogger, IReadOnlyDictionary{string, string}, string, string, IReadOnlyList{string})"/>
    /// carrying the bundle's <c>@@</c>-include paths as well (MeshWeaver#4280) — see the
    /// <c>SeedDetailed</c> overload of the same arity.
    /// </summary>
    public static IObservable<bool> Seed(
        IMessageHub hub,
        string nodeTypePath,
        byte[] assemblyBytes,
        byte[]? pdbBytes,
        string? frameworkMvid,
        ILogger? logger,
        IReadOnlyDictionary<string, string>? dependencies,
        string? sourceFingerprint,
        string? moduleVersion,
        IReadOnlyList<string>? sourcePaths,
        IReadOnlyList<string>? sourceIncludes)
        => SeedDetailed(hub, nodeTypePath, assemblyBytes, pdbBytes, frameworkMvid, logger, dependencies,
                sourceFingerprint, moduleVersion, sourcePaths, sourceIncludes)
            .Select(IsCovered);

    /// <summary>What <see cref="DecideAfterStaleDecline"/> concluded for one declined entry.</summary>
    public enum StaleDeclineAction
    {
        /// <summary>The build the record names loads on this process — it keeps serving and the
        /// bundle is left aside (the pre-existing decline).</summary>
        KeepLiveBuild = 1,

        /// <summary>Adopt the version-compatible bundle as the last build this mesh holds
        /// (<see cref="BuildProvenance.StaleAdopted"/>): a page now, on bytes for THIS framework
        /// identity.</summary>
        AdoptBundle = 2,

        /// <summary>No bundle can serve and this mesh compiles module content: clear the
        /// dangling coordinates and dispatch a compile of the live source
        /// (<see cref="AfterStaleDecline"/>).</summary>
        DispatchCompile = 3,

        /// <summary>Leave the record exactly as it is — a compile is already in flight, or there
        /// is nothing to clear.</summary>
        LeaveRecord = 4,

        /// <summary>Nothing this process can do will serve the type: no loadable build, no
        /// compatible bundle, and this mesh does not compile. Said at Critical by the caller.</summary>
        Unservable = 5,
    }

    /// <summary>
    /// 🚨 THE RULE for a bundle DECLINED on its source fingerprint, as a checkable table — the
    /// decision <c>AfterStaleDeclineObserved</c> acts on, pure so the ordering is pinned rather
    /// than read out of an Rx pipeline (<c>StaleDeclinePrefersBundleTest</c>).
    ///
    /// <para><b>A compatible bundle beats a local compile</b> (the tolerance directive of
    /// 2026-09-12, <i>"it should all be tolerant"</i>, plus two UNATTRIBUTED, unverified statements
    /// received mid-session — <i>"compile must happen on CI — at runtime you must resolve a package
    /// version, not try to compile"</i> — flagged in the PR, not claimed as the maintainer's; if
    /// they are not endorsed, drop the AdoptBundle row for a compiling mesh and nothing else in
    /// the rule changes). When the build the record names does not
    /// load on this process and a bundle for THIS framework identity is in hand whose module
    /// version is compatible (or unknown), that bundle is adopted as the last build the mesh holds
    /// — a page renders on CI-built bytes immediately — instead of clearing the coordinates and
    /// dispatching Roslyn, which is a wait every instance of the type sat out behind the
    /// "did not settle" overlay on memex 2026-09-12. A mesh that compiles module content still
    /// converges: the stale-adopted record reads dirty and the next release request rebuilds it
    /// from source in the background, behind a page that is already up.</para>
    ///
    /// <para>Every other row is the pre-existing behaviour: a build that resolves here is kept; a
    /// compile already in flight is never stamped over on a compiling mesh (its terminal write
    /// would race the adoption's) — a non-compiling mesh still adopts, as it did; a compiling
    /// mesh with no compatible bundle dispatches; a non-compiling mesh with none is unservable.</para>
    /// </summary>
    /// <param name="observed">The owner's current definition.</param>
    /// <param name="liveBuildResolvesHere">The record's build loads on this process.</param>
    /// <param name="canCompileLocally">This mesh compiles module content for this partition.</param>
    /// <param name="bundleAdoptable">A bundle for this identity is in hand and its module version
    /// is compatible or unknown — never a MAJOR-incompatible one.</param>
    public static StaleDeclineAction DecideAfterStaleDecline(
        NodeTypeDefinition observed, bool liveBuildResolvesHere, bool canCompileLocally, bool bundleAdoptable)
    {
        ArgumentNullException.ThrowIfNull(observed);
        if (liveBuildResolvesHere)
            return StaleDeclineAction.KeepLiveBuild;
        var inFlight = observed.CompilationStatus is CompilationStatus.Pending or CompilationStatus.Compiling;
        if (inFlight)
            return !canCompileLocally && bundleAdoptable
                ? StaleDeclineAction.AdoptBundle
                : StaleDeclineAction.LeaveRecord;
        if (bundleAdoptable)
            return StaleDeclineAction.AdoptBundle;
        if (!canCompileLocally)
            return StaleDeclineAction.Unservable;
        return string.IsNullOrEmpty(observed.LatestAssemblyPath)
               && string.IsNullOrEmpty(observed.LatestAssemblyCollection)
            ? StaleDeclineAction.LeaveRecord
            : StaleDeclineAction.DispatchCompile;
    }

    /// <summary>
    /// 🚨 MeshWeaver#9045 — whether a fingerprint-mismatched bundle is merely SUPERSEDED: the
    /// record already serves an adopted build VERIFIED on the live sources (its
    /// <see cref="NodeTypeDefinition.BuildProvenance"/> is <see cref="BuildProvenance.AdoptedVerified"/>
    /// and its <see cref="NodeTypeDefinition.AdoptedSourceFingerprint"/> equals
    /// <paramref name="liveFingerprint"/>) and the offered bundle's module version is strictly
    /// OLDER than that build's. Such a decline needs no action — the type already runs the newer,
    /// matching build — so it is logged below Warning and without the rebake advice. Pure, so the
    /// rule is pinned by a test rather than read out of an Rx pipeline. Anything it cannot decide
    /// (an unparseable version, no adopted fingerprint) answers <c>false</c>: the Warning stays.
    ///
    /// <para>🚨 <b>The comparison is CORE-ONLY</b> (MAJOR.MINOR.PATCH; a pre-release or build suffix is
    /// cut, not ordered): <c>4.5.1-ci.1</c> offered over an adopted <c>4.5.1</c> compares EQUAL, not
    /// older, so it keeps the Warning. Deliberate — a pre-release of the adopted version is not an
    /// older RELEASE, and deciding SemVer pre-release precedence here would pretend to an ordering the
    /// CI-minted suffixes do not promise. The direction is the safe one: undecided keeps the Warning.</para>
    /// </summary>
    /// <param name="observed">The owner's current definition.</param>
    /// <param name="offeredModuleVersion">The bundle's recorded module version.</param>
    /// <param name="liveFingerprint">The live source fingerprint.</param>
    public static bool IsSupersededOffer(
        NodeTypeDefinition observed, string? offeredModuleVersion, string? liveFingerprint)
    {
        ArgumentNullException.ThrowIfNull(observed);
        // VERIFIED is a recorded verdict (BuildProvenance.AdoptedVerified), not inferred from the
        // fingerprint alone: an adopted-but-unverified or stale-adopted record may still need action.
        if (observed.BuildProvenance is not BuildProvenance.AdoptedVerified
            || string.IsNullOrEmpty(liveFingerprint)
            || !string.Equals(observed.AdoptedSourceFingerprint, liveFingerprint, StringComparison.Ordinal))
            return false;
        return CompareVersionCore(offeredModuleVersion, observed.AdoptedModuleVersion) is < 0;
    }

    /// <summary>
    /// Whether the record already carries the owner's refusal of exactly this offer: a bundle with
    /// NO source fingerprint, at the module version the refusal names, that the version rule (a
    /// MAJOR bump, or the stale-adoption bound, Systemorph/Memex#668) still refuses. A bundle that
    /// states a fingerprint is judged on it instead. A moved source version, another offer or a
    /// raised bound answers <c>false</c>, and the owner judges afresh. Pure.
    /// </summary>
    /// <param name="observed">The owner's current definition.</param>
    /// <param name="sourceFingerprint">The bundle's source fingerprint, or null (legacy).</param>
    /// <param name="moduleVersion">The bundle's module version, or null.</param>
    /// <param name="maxMinorVersionsBehind">The mesh's stale-adoption bound.</param>
    internal static bool OwnerAlreadyRefused(
        NodeTypeDefinition observed, string? sourceFingerprint, string? moduleVersion, int maxMinorVersionsBehind)
    {
        ArgumentNullException.ThrowIfNull(observed);
        return sourceFingerprint is not { Length: > 0 }
            && observed.BuildProvenance is BuildProvenance.AdoptionRefused
            && observed.RequestedSourceStampAt is null
            && observed.AdoptedSourceFingerprint is not { Length: > 0 }
            && string.Equals(observed.AdoptedModuleVersion, moduleVersion, StringComparison.Ordinal)
            && NodeTypeCompilationHelpers.BundleIsAnOlderRelease(moduleVersion, observed.CurrentModuleVersion)
            && (StaleAdoptionBound.Exceeds(moduleVersion, observed.CurrentModuleVersion, maxMinorVersionsBehind)
                || ModuleVersionCompatibility.Refuses(moduleVersion, observed.CurrentModuleVersion));
    }

    /// <summary>
    /// 🚨 MeshWeaver#9463 — whether a fingerprint-mismatched offer is AHEAD of the instance's synced
    /// source: the offer's MAJOR.MINOR is strictly above the live source's. The live source states
    /// only its series (<c>4.1</c>), so a same-series offer (<c>4.1.19</c> over <c>4.1</c>) is NOT
    /// decidable as ahead and keeps the stale-bake Warning; so does anything that does not parse.
    /// Measured: Hosting 4.15.23 offered over a live 4.1 whose sync was held by its platform floor.
    /// </summary>
    /// <param name="offeredModuleVersion">The bundle's recorded module version.</param>
    /// <param name="currentModuleVersion">The live source's module version.</param>
    public static bool IsOfferAheadOfSyncedSource(string? offeredModuleVersion, string? currentModuleVersion)
    {
        var offered = CompareVersionCore(offeredModuleVersion, "0.0.0") is null ? null : SeriesOf(offeredModuleVersion);
        var current = CompareVersionCore(currentModuleVersion, "0.0.0") is null ? null : SeriesOf(currentModuleVersion);
        return offered is { } o && current is { } c && CompareVersionCore(o, c) is > 0;

        static string? SeriesOf(string? v)
        {
            var text = v!.Trim().TrimStart('v', 'V');
            var end = text.IndexOfAny(['-', '+']);
            if (end >= 0)
                text = text[..end];
            var parts = text.Split('.');
            return parts.Length >= 2 ? $"{parts[0]}.{parts[1]}" : null;
        }
    }

    /// <summary>Compares the numeric MAJOR.MINOR.PATCH cores of two SemVer-ish strings; null when
    /// either does not parse (a content hash, a word). Reads what <see cref="ModuleVersionCompatibility.MajorOf"/>
    /// reads — surrounding whitespace and a leading <c>v</c> dropped, a <c>-</c>/<c>+</c> suffix cut —
    /// and parses that ONE text strictly, so a hash (<c>221c6c28…</c>: a letter inside a part) and a
    /// word answer null here without a separate pre-check (MeshWeaver#9508).</summary>
    private static int? CompareVersionCore(string? left, string? right)
    {
        static Version? Core(string? v)
        {
            if (string.IsNullOrWhiteSpace(v))
                return null;
            var text = v.Trim();
            if (text[0] is 'v' or 'V')
                text = text[1..];
            var end = text.IndexOfAny(['-', '+']);
            if (end >= 0)
                text = text[..end];
            var parts = text.Split('.');
            if (parts.Length > 3)
                return null;
            // Parsed ONCE, with one NumberStyles, so the check and the value cannot drift apart.
            var numbers = new int[3];
            for (var i = 0; i < parts.Length; i++)
                if (!int.TryParse(parts[i], System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out numbers[i]))
                    return null;
            return new Version(numbers[0], numbers[1], numbers[2]);
        }
        var l = Core(left);
        var r = Core(right);
        return l is null || r is null ? null : l.CompareTo(r);
    }

    /// <summary>
    /// 🚨 <b>How loudly the stale-adoption bound (Memex#668) is reported for one decline</b> — pure, so
    /// the level is pinned (<c>StaleBoundLogLevelTest</c>) rather than read out of an Rx pipeline.
    /// Called only for a bundle that is same-MAJOR but past the bound, i.e. one
    /// <see cref="DecideAfterStaleDecline"/> was asked about with <c>bundleAdoptable: false</c>
    /// BECAUSE of the bound.
    ///
    /// <para>The bound refuses ONE thing: adopting these bytes as the last build the mesh holds. It
    /// therefore changes the outcome only where <see cref="DecideAfterStaleDecline"/> would
    /// otherwise have answered <see cref="StaleDeclineAction.AdoptBundle"/>. Everywhere else — the
    /// live build resolves here, or a compile is in flight on a compiling mesh — the bundle is
    /// declined exactly as it would have been within the bound, and the
    /// decline line already prints the distance and the bound: <see cref="LogLevel.None"/>, no
    /// further line. Where the bound DID refuse an adoption: <see cref="LogLevel.Warning"/> when a
    /// compile of the current source follows (the type converges; that is the bound working) or the
    /// record is left as it is (it claims no build, or a compile is in flight on a mesh that does
    /// not compile), and
    /// <see cref="LogLevel.Critical"/> when nothing can serve the type (said by the unservable
    /// branch, with the bound's reason).</para>
    ///
    /// <para>Measured (MeshWeaver#8744, #8745, 2026-12-02): the line used to be said at Error before
    /// any of this was known — 741 Errors in five hours on one instance, every one followed by
    /// "compiling instead", zero unservable. An Error that needs no action trains the reader to
    /// skip the Errors that do.</para>
    /// </summary>
    /// <param name="observed">The owner's current definition.</param>
    /// <param name="liveBuildResolvesHere">The record's build loads on this process.</param>
    /// <param name="canCompileLocally">This mesh compiles module content for this partition.</param>
    public static LogLevel StaleBoundLogLevel(
        NodeTypeDefinition observed, bool liveBuildResolvesHere, bool canCompileLocally)
    {
        ArgumentNullException.ThrowIfNull(observed);
        if (DecideAfterStaleDecline(observed, liveBuildResolvesHere, canCompileLocally, bundleAdoptable: true)
            is not StaleDeclineAction.AdoptBundle)
            return LogLevel.None;
        return DecideAfterStaleDecline(observed, liveBuildResolvesHere, canCompileLocally, bundleAdoptable: false)
            is StaleDeclineAction.Unservable
            ? LogLevel.Critical
            : LogLevel.Warning;
    }

    /// <summary>
    /// 🚨 <b>A stale-source decline must never leave a DANGLING record</b> (measured on
    /// memex.systemorph.com, 2026-09-08). The decline-before-writing branch below leaves "the live
    /// build's coordinates in place" on the reasoning that the live build is serving. On a pod
    /// that has restarted since that build, the coordinates name a <c>local</c> collection path in
    /// a dead pod's <c>/tmp</c>: NO process can load them, nothing dispatched a compile (this
    /// branch's own comment claimed "the caller compiles" — it does not; the sweep reads the
    /// decline as "compile-instead" only for a bundle declined WHOLE), and every reader degraded
    /// the type's content to an untyped element for hours on both replicas.
    ///
    /// <para>This is the pure decision: given the owner's current record and whether its claimed
    /// build resolves on THIS process, the record to write — <c>Pending</c> through the one door,
    /// coordinates cleared so nothing serves a build that is not there — or <c>null</c> to leave
    /// it alone: the build resolves, a compile is already in flight, the record claims no build,
    /// or this mesh may not compile (the caller then logs Critical, as the refusal path does).
    /// Once per decline, never per activation: the <c>Pending</c>/<c>Compiling</c> guard makes a
    /// second decline of the same record a no-op.</para>
    ///
    /// <para>Since 2026-09-12 the caller consults <see cref="DecideAfterStaleDecline"/> FIRST and
    /// reaches this dispatch only for <see cref="StaleDeclineAction.DispatchCompile"/> — a
    /// compatible bundle for the live identity is adopted instead of compiled.</para>
    /// </summary>
    /// <param name="observed">The owner's current definition.</param>
    /// <param name="liveBuildResolvesHere">Whether the assembly store answered a path for the
    /// record's <see cref="NodeTypeDefinition.LastCompiledVersion"/> on this process.</param>
    /// <param name="canCompileLocally">The inverse of <see cref="RequirePrebuilt"/>.</param>
    /// <param name="modulesHash">The live module fingerprint, for the dispatch token.</param>
    public static NodeTypeDefinition? AfterStaleDecline(
        NodeTypeDefinition observed, bool liveBuildResolvesHere, bool canCompileLocally, string? modulesHash)
    {
        ArgumentNullException.ThrowIfNull(observed);
        if (liveBuildResolvesHere || !canCompileLocally)
            return null;
        if (observed.CompilationStatus is CompilationStatus.Pending or CompilationStatus.Compiling)
            return null;
        if (string.IsNullOrEmpty(observed.LatestAssemblyPath) && string.IsNullOrEmpty(observed.LatestAssemblyCollection))
            return null;
        return NodeTypeCompilationHelpers.DispatchPending(observed, modulesHash) with
        {
            // The exact pair HasUsableBuild reads, plus the served-build identity — a record
            // naming bytes no process can load must not read as "usable" to anyone.
            LatestAssemblyCollection = null,
            LatestAssemblyPath = null,
            LatestAssemblyMvid = null,
            // The snapshot of a build that no longer exists — leaving it would read !IsDirty over
            // nothing, the same unearned claim the refusal path clears.
            CompiledSources = null,
        };
    }

    /// <summary>
    /// <see cref="Seed(IMessageHub, string, byte[], byte[], string, ILogger, IReadOnlyDictionary{string, string}, string)"/>,
    /// answering WHICH outcome. Cold: the write runs on Subscribe.
    /// </summary>
    /// <param name="hub">The calling hub.</param>
    /// <param name="nodeTypePath">Mesh path of the NodeType this assembly implements.</param>
    /// <param name="assemblyBytes">The compiled assembly.</param>
    /// <param name="pdbBytes">Symbols, when the assembly does not embed them.</param>
    /// <param name="frameworkMvid">The framework build identity the bytes were compiled against,
    /// as recorded by the producer. <c>null</c> declines the seed.</param>
    /// <param name="logger">Diagnostics. Every decline is logged with its reason.</param>
    /// <param name="dependencies">The producer's per-type dependency record, or <c>null</c> for a
    /// legacy bundle.</param>
    /// <param name="sourceFingerprint">🚨 <b>The producer's CONTENT fingerprint of the sources these
    /// bytes were built from</b> — <c>NodeTypeSourceFingerprint.Compute</c> shape (#2813), which is
    /// what <c>BundleReader.Payload.SourceFingerprint</c> carries. Stamped onto the node, where the
    /// OWNER compares it against its own live source set before honouring the adoption's
    /// <c>RequestedSourceStampAt</c>. <c>null</c> for a legacy bundle that records none: the
    /// adoption still lands, but as <c>BuildProvenance.AdoptedUnverified</c> — never silently as
    /// verified.
    ///
    /// <para>A separate OVERLOAD rather than an eighth optional parameter: the seven-parameter form
    /// is public surface, and adding an optional parameter to it is a BINARY break the compatibility
    /// gate is right to refuse. This parameter carries no default, so the two forms stay distinct —
    /// and the seven-argument one is now <c>Obsolete(error)</c>, because a call that silently means
    /// "unverified" is exactly how the refusal above stayed unreachable.</para></param>
    public static IObservable<SeedOutcome> SeedDetailed(
        IMessageHub hub,
        string nodeTypePath,
        byte[] assemblyBytes,
        byte[]? pdbBytes,
        string? frameworkMvid,
        ILogger? logger,
        IReadOnlyDictionary<string, string>? dependencies,
        string? sourceFingerprint)
        => SeedDetailed(hub, nodeTypePath, assemblyBytes, pdbBytes, frameworkMvid, logger, dependencies,
            sourceFingerprint, moduleVersion: null);

    /// <summary>
    /// <see cref="SeedDetailed(IMessageHub, string, byte[], byte[], string, ILogger, IReadOnlyDictionary{string, string}, string)"/>
    /// carrying the bundle manifest's module <paramref name="moduleVersion"/> (MeshWeaver#3583).
    /// Null from a producer that recorded none — the compatibility rule then answers UNKNOWN,
    /// which never refuses.
    /// </summary>
    public static IObservable<SeedOutcome> SeedDetailed(
        IMessageHub hub,
        string nodeTypePath,
        byte[] assemblyBytes,
        byte[]? pdbBytes,
        string? frameworkMvid,
        ILogger? logger,
        IReadOnlyDictionary<string, string>? dependencies,
        string? sourceFingerprint,
        string? moduleVersion)
        => SeedDetailed(hub, nodeTypePath, assemblyBytes, pdbBytes, frameworkMvid, logger, dependencies,
            sourceFingerprint, moduleVersion, sourcePaths: null);

    /// <summary>
    /// <see cref="SeedDetailed(IMessageHub, string, byte[], byte[], string, ILogger, IReadOnlyDictionary{string, string}, string, string)"/>
    /// carrying the bundle's source PATHS as well (MeshWeaver#4280) — the key set of the manifest's
    /// <c>sourceVersions</c>, stamped as <see cref="NodeTypeDefinition.AdoptedSourcePaths"/> so
    /// the owner can tell a live set that MOVED past the bundle from one still ARRIVING, and read
    /// here by the pre-write decline for the same distinction. Null from a producer that recorded
    /// none — the judgement then rests on the fingerprint alone, exactly as before.
    /// </summary>
    public static IObservable<SeedOutcome> SeedDetailed(
        IMessageHub hub,
        string nodeTypePath,
        byte[] assemblyBytes,
        byte[]? pdbBytes,
        string? frameworkMvid,
        ILogger? logger,
        IReadOnlyDictionary<string, string>? dependencies,
        string? sourceFingerprint,
        string? moduleVersion,
        IReadOnlyList<string>? sourcePaths)
        => SeedDetailed(hub, nodeTypePath, assemblyBytes, pdbBytes, frameworkMvid, logger, dependencies,
            sourceFingerprint, moduleVersion, sourcePaths, sourceIncludes: null);

    /// <summary>
    /// <see cref="SeedDetailed(IMessageHub, string, byte[], byte[], string, ILogger, IReadOnlyDictionary{string, string}, string, string, IReadOnlyList{string})"/>
    /// carrying the bundle's <c>@@</c>-include paths as well (MeshWeaver#4280, second finding on
    /// #4293) — the manifest's <c>sourceIncludes</c>, stamped as
    /// <see cref="NodeTypeDefinition.AdoptedSourceIncludes"/> and read by the pre-write decline
    /// beside the query-resolved paths. Null from a producer that recorded none.
    /// </summary>
    public static IObservable<SeedOutcome> SeedDetailed(
        IMessageHub hub,
        string nodeTypePath,
        byte[] assemblyBytes,
        byte[]? pdbBytes,
        string? frameworkMvid,
        ILogger? logger,
        IReadOnlyDictionary<string, string>? dependencies,
        string? sourceFingerprint,
        string? moduleVersion,
        IReadOnlyList<string>? sourcePaths,
        IReadOnlyList<string>? sourceIncludes)
        => SeedDetailed(hub, nodeTypePath, assemblyBytes, pdbBytes, frameworkMvid, logger, dependencies,
            sourceFingerprint, moduleVersion, sourcePaths, sourceIncludes,
            producerPlatformVersion: null, platformCeiling: null);

    /// <summary>
    /// <see cref="SeedDetailed(IMessageHub, string, byte[], byte[], string, ILogger, IReadOnlyDictionary{string, string}, string, string, IReadOnlyList{string}, IReadOnlyList{string})"/>
    /// carrying the bundle's platform RANGE (policy <c>platform-backwards-compatibility</c>): the
    /// FLOOR (<c>producerPlatformVersion</c>, the build that produced the bytes) and the CEILING
    /// (<c>platformCeiling</c>, open when null). Bytes adopt only when the key matches and
    /// floor &lt;= running &lt;= ceiling; the adopted record carries both, so every later reader
    /// judges the same range.
    /// </summary>
    public static IObservable<SeedOutcome> SeedDetailed(
        IMessageHub hub,
        string nodeTypePath,
        byte[] assemblyBytes,
        byte[]? pdbBytes,
        string? frameworkMvid,
        ILogger? logger,
        IReadOnlyDictionary<string, string>? dependencies,
        string? sourceFingerprint,
        string? moduleVersion,
        IReadOnlyList<string>? sourcePaths,
        IReadOnlyList<string>? sourceIncludes,
        string? producerPlatformVersion,
        string? platformCeiling)
        // 🚨 #6060 — DEFERRED, and the LEAVING check first. The gates below resolve from the hub's
        // service provider, and a hub whose teardown has finished has disposed it: resolved at CALL
        // time, ahead of the #3129 leaving check, the closed-type-set gate threw
        // ObjectDisposedException synchronously out of Seed — a sweep pass faulted instead of being
        // told "not adopted". IsLeaving reads IsShuttingDown before it touches the provider, so
        // asking it first means no gate below ever resolves from a provider the hub no longer owns;
        // Defer makes every check describe the hub at SUBSCRIBE time, the per-node boundary at
        // which a pass in flight runs it (see SeedAdmitted).
        => Observable.Defer(() => hub.IsLeaving()
            ? NotSeededLeaving(nodeTypePath, logger)
            : SeedGated(hub, nodeTypePath, assemblyBytes, pdbBytes, frameworkMvid, logger, dependencies,
                sourceFingerprint, moduleVersion, sourcePaths, sourceIncludes, producerPlatformVersion,
                platformCeiling));

    /// <summary>The producer's edge JSON is plain web JSON (camelCase, no type discriminator).</summary>
    private static readonly System.Text.Json.JsonSerializerOptions BundleEdgeJson =
        new(System.Text.Json.JsonSerializerDefaults.Web);

    /// <summary>
    /// After a seed, writes the producer's forward dependency edges (<paramref name="edges"/>, a
    /// <see cref="DependencyEdgeSet"/> as the bundle carried it) for the build the record now serves,
    /// then passes <paramref name="outcome"/> through unchanged. Only a COVERED outcome writes
    /// (<see cref="IsCovered"/>: adopted, or the standing build kept), and only while the record names
    /// the bundle's build (<c>DependencyEdgeSetWriter.WriteAdopted</c>). Offered to the
    /// <see cref="MeshPublicationGate"/> behind the adoption stamp, so a stamp HELD while this
    /// process is provisional is released first and the edges follow it. A missing, unreadable or
    /// failed set never changes the seeding verdict — the graph then reads that type as unknown.
    /// </summary>
    /// <param name="hub">The seeding hub.</param>
    /// <param name="nodeTypePath">The NodeType the bytes implement.</param>
    /// <param name="edges">The bundle's edge set JSON, or null (a producer that recorded none).</param>
    /// <param name="outcome">The seed's verdict.</param>
    /// <param name="logger">Diagnostics.</param>
    public static IObservable<SeedOutcome> WithAdoptedEdges(
        IMessageHub hub, string nodeTypePath, System.Text.Json.JsonElement? edges, SeedOutcome outcome, ILogger? logger)
    {
        if (edges is not { ValueKind: System.Text.Json.JsonValueKind.Object } json || !IsCovered(outcome))
            return Observable.Return(outcome);
        DependencyEdgeSet? set;
        try
        {
            // Plain web (camelCase) JSON, as the producer wrote it — no type discriminator.
            set = System.Text.Json.JsonSerializer.Deserialize<DependencyEdgeSet>(json.GetRawText(), BundleEdgeJson);
        }
        catch (System.Text.Json.JsonException ex)
        {
            logger?.LogWarning(ex, "The bundle's dependency edges for {NodeTypePath} are unreadable — not written", nodeTypePath);
            return Observable.Return(outcome);
        }
        if (set is null || !string.Equals(set.Source, nodeTypePath, StringComparison.Ordinal))
            return Observable.Return(outcome);
        // 🚨 The edge write is offered to the SAME join point as the adoption stamp, after it. While
        // this process is provisional the stamp is only QUEUED (SeedObserved → MeshPublicationGate.Offer),
        // so the record still names the previous build and an immediate write would see it and
        // write nothing — and admission would then release the stamp alone, leaving the adopted
        // build without its edges. Queued behind the stamp, the gate releases both in offer order
        // (sequentially), so the write runs once the record names the adopted build; a refused
        // process discards both. Unarmed / admitted, the stamp has already committed and this runs
        // at once.
        var gate = hub.ServiceProvider.GetService<MeshPublicationGate>();
        IObservable<System.Reactive.Unit> Edges() =>
            MeshWeaver.Graph.Configuration.DependencyEdgeSetWriter.WriteAdopted(hub, set, logger)
                .LastOrDefaultAsync();
        return (gate is null ? Edges() : gate.Publish($"adopted dependency edges for {nodeTypePath}", Edges))
            .IgnoreElements()
            .Concat(Observable.Return(System.Reactive.Unit.Default))
            .Select(_ => outcome);
    }

    private static IObservable<SeedOutcome> NotSeededLeaving(string nodeTypePath, ILogger? logger)
    {
        logger?.LogInformation(
            "Prebuilt assembly for {NodeTypePath} NOT seeded: this hub is LEAVING (#3129: "
            + "shutting down, or hosted by a process that has begun stopping) — a leaving hub "
            + "writes nothing on a NodeType every generation shares; the next generation seeds "
            + "its own bundles",
            nodeTypePath);
        return Observable.Return(SeedOutcome.NotSeeded);
    }

    private static IObservable<SeedOutcome> SeedGated(
        IMessageHub hub,
        string nodeTypePath,
        byte[] assemblyBytes,
        byte[]? pdbBytes,
        string? frameworkMvid,
        ILogger? logger,
        IReadOnlyDictionary<string, string>? dependencies,
        string? sourceFingerprint,
        string? moduleVersion,
        IReadOnlyList<string>? sourcePaths,
        IReadOnlyList<string>? sourceIncludes,
        string? producerPlatformVersion,
        string? platformCeiling)
    {
        // A CLOSED type set (ClosedTypeSet) adopts nothing onto a database NodeType: every
        // adoption — the boot seeders, the published root, an on-demand seed — writes through here,
        // so this is the one place that makes "no type definition is adopted" true for all of them.
        if (hub.ServiceProvider.IsClosedTypeSet())
        {
            logger?.LogInformation(
                "Prebuilt assembly for {NodeTypePath} NOT SEEDED: {Key}=true — a closed type set "
                + "adopts no database NodeType", nodeTypePath, ClosedTypeSet.ConfigKey);
            return Observable.Return(SeedOutcome.NotSeeded);
        }
        // 🚨 THE GATE — the platform COMPATIBILITY rule (policy platform-backwards-compatibility):
        // the bytes' compatibility key must be the live one, and the running build must sit inside
        // the bytes' platform range (floor = the producing build, ceiling = open unless declared).
        // A floor/ceiling decline is LOUD (Warning, both versions named): bytes from a NEWER build
        // must never be adopted, and nothing here recompiles them away silently.
        if (DeclineReason(frameworkMvid, producerPlatformVersion, platformCeiling,
                LiveFrameworkMvid, NodeTypeCompilationHelpers.LivePlatformVersion) is { } rangeReason)
        {
            var outOfRange = string.Equals(frameworkMvid, LiveFrameworkMvid, StringComparison.Ordinal);
            if (outOfRange)
                logger?.LogWarning(
                    "Prebuilt assembly for {NodeTypePath} DECLINED (platform range): {Reason}",
                    nodeTypePath, rangeReason);
            else
                logger?.LogInformation(
                    "Prebuilt assembly for {NodeTypePath} DECLINED: {Reason} — compiling instead",
                    nodeTypePath, rangeReason);
            return Observable.Return(SeedOutcome.DeclinedIdentity);
        }
        return SeedAdmitted(hub, nodeTypePath, assemblyBytes, pdbBytes, frameworkMvid, logger, dependencies,
            sourceFingerprint, moduleVersion, sourcePaths, sourceIncludes, producerPlatformVersion, platformCeiling);
    }

    private static IObservable<SeedOutcome> SeedAdmitted(
        IMessageHub hub,
        string nodeTypePath,
        byte[] assemblyBytes,
        byte[]? pdbBytes,
        string? frameworkMvid,
        ILogger? logger,
        IReadOnlyDictionary<string, string>? dependencies,
        string? sourceFingerprint,
        string? moduleVersion,
        IReadOnlyList<string>? sourcePaths,
        IReadOnlyList<string>? sourceIncludes,
        string? producerPlatformVersion,
        string? platformCeiling)
    {
        // 🚨 THE GATE (key half, re-stated for a direct reader of this body). FrameworkVersion is the resolved framework build identity — a content/
        // surface identity, not a version string — and the assembly-store key carries the first
        // eight characters of it. So seeding bytes built against a different framework writes
        // them under the LIVE framework's tag, where the store reports them as a usable build:
        // the rebuild that was needed is suppressed, and the ABI mismatch surfaces as a
        // TypeLoadException inside a collectible ALC at activation — no overlay, no compile
        // error, nothing to grep.
        //
        // Declining is always safe; adopting on faith is not. So an identity that is absent or
        // different declines, and the caller compiles.
        if (DeclineReason(frameworkMvid) is { } reason)
        {
            logger?.LogInformation(
                "Prebuilt assembly for {NodeTypePath} DECLINED: {Reason} — compiling instead",
                nodeTypePath, reason);
            return Observable.Return(SeedOutcome.DeclinedIdentity);
        }

        // The per-type dependency record (#1707 slice 2): the framework gate above proves the
        // PLATFORM surface matches; this proves the MODULE/toolchain bindings do too — the store
        // key cannot see either, so an unvalidated adopt would suppress a needed rebuild exactly
        // like a framework mismatch would.
        // 🚨 #3934 — the DECLINE NAMES ITS OWN SHAPE. A module entry is a FLOOR, so "the record did
        // not validate" now has three distinguishable causes with three different remedies, and a
        // fixed sentence for all three is what left three investigations across three repos unable
        // to tell an ordinary framework roll from a module drift (Doc/Architecture/DependencyRecordFloor).
        // FloorNotMet says "land a newer module"; NotChecked says "nothing was established here",
        // which is never a clean bill and is exactly as declining as a drift.
        if (dependencies is not null
            && CompiledDependencies.Validate(
                dependencies,
                NodeTypeCompilationHelpers.DependencyIdResolverOf(hub),
                NodeTypeCompilationHelpers.ProcessToolchainId) is { IsSatisfied: false } outcome)
        {
            logger?.LogInformation(
                "Prebuilt assembly for {NodeTypePath} DECLINED: dependency record {Status} — "
                + "{Mismatch} — compiling instead",
                nodeTypePath, outcome.Status, outcome.Problem);
            return Observable.Return(SeedOutcome.DeclinedDependencies);
        }

        // 🚨 DEFERRED — the leaving check below must run at SUBSCRIBE time, not at call time. The
        // bundle seeder builds one Seed per assembly and runs them under Concat, so each is
        // subscribed only when its predecessor completes; a check taken when the pipeline was
        // BUILT would describe the process as it was minutes earlier. Evaluated here, it is the
        // per-node boundary at which a pass in flight stops once shutdown begins.
        return Observable.Defer(() =>
        {
            // 🚨 #3129 — A LEAVING HUB WRITES NOTHING ON A NODE EVERY GENERATION SHARES. The
            // NodeType node is one record for the whole deployment; a pod under SIGTERM (a 30-minute
            // termination grace period, circuits still held) is not the pod that will serve this
            // type, and its adoption is exactly as authoritative as a healthy pod's — which is the
            // problem: the stamp below REPLACES the coordinates the live build serves under, and
            // when the owner then refuses the adoption (#2813) it CLEARS them. On the roll measured
            // in #3129 the terminating pod did that 1424 times in 25 minutes, and every healthy
            // pod's instances of the type sat on the fallback card for the 120 s self-heal bound,
            // per type, per roll. Same rule as #3109 gave BuildupActions: nothing starts on a hub
            // that is leaving. Emits false — "not adopted", the caller's ordinary compile signal —
            // so a seeding pass is never parked on it. IsLeaving reads the host lifetime too, not
            // only IsShuttingDown: the mesh is disposed at the very END of host shutdown, so the
            // hub signal alone is false for the whole grace period (see HubLeavingExtensions).
            if (hub.IsLeaving())
                return NotSeededLeaving(nodeTypePath, logger);

            var workspace = hub.GetWorkspace();

            // 🚨 RESERVE BEFORE TOUCHING THE STREAM (#1763). Opening the type's node stream ACTIVATES
            // its hub, and activation is what arms the first-build kickoff — so without the
            // reservation the seeder's own probe started the Roslyn compile this adoption exists to
            // avoid, and that compile overwrote the adopted build milliseconds later. The reservation
            // has to be taken before the subscribe below, which is why it wraps the whole pipeline in
            // an Observable.Using rather than sitting inside a SelectMany. See
            // NodeTypeAdoptionRegistry for the measured trace.
            var reservations = hub.ServiceProvider.GetService<NodeTypeAdoptionRegistry>();

            return Observable.Using(
                () => reservations?.Reserve(nodeTypePath) ?? NoReservation.Instance,
                _ => workspace.GetMeshNodeStream(nodeTypePath)
                .Where(node => node is not null)
                .Take(1)
                .SelectMany(node => SeedObserved(
                    hub, workspace, node!, nodeTypePath, assemblyBytes, pdbBytes, logger,
                    dependencies, sourceFingerprint, moduleVersion, sourcePaths, sourceIncludes,
                    producerPlatformVersion, platformCeiling)));
        });
    }

    /// <summary>The half of <see cref="Seed(IMessageHub, string, byte[], byte[], string, ILogger, IReadOnlyDictionary{string, string}, string)"/>
    /// that runs once the owner's current snapshot of the node is in hand.</summary>
    private static IObservable<SeedOutcome> SeedObserved(
        IMessageHub hub,
        IWorkspace workspace,
        MeshNode node,
        string nodeTypePath,
        byte[] assemblyBytes,
        byte[]? pdbBytes,
        ILogger? logger,
        IReadOnlyDictionary<string, string>? dependencies,
        string? sourceFingerprint,
        string? moduleVersion,
        IReadOnlyList<string>? sourcePaths,
        IReadOnlyList<string>? sourceIncludes,
        string? producerPlatformVersion,
        string? platformCeiling)
    {
        var observed = node.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions);
        if (observed is null)
        {
            logger?.LogInformation(
                "Prebuilt assembly for {NodeTypePath} DECLINED: node content is not a "
                + "NodeTypeDefinition", nodeTypePath);
            return Observable.Return(SeedOutcome.NotSeeded);
        }

        // 🚨 #2813 / #3129 — DECLINE BEFORE WRITING WHEN THE REFUSAL IS ALREADY DECIDABLE. The
        // owner's three-way check (ApplyAdoptedSourceStamp) exists because this write is
        // cross-hub and the owner's live source set may not be published yet (#1834) — an
        // INCONCLUSIVE snapshot must not refuse. But the snapshot in hand here is the owner's own
        // current state, and when it ALREADY carries a live fingerprint that disagrees with the
        // producer's, the refusal is certain: sources only ever move the live fingerprint further
        // from a bundle baked earlier. Writing anyway is what #3129 measured as the clobber — the
        // stamp REPLACES the coordinates of the build actually serving with the stale bundle's,
        // the owner refuses, and the refusal has nothing left to leave in place but the rejected
        // build's coordinates, so it clears them and every other pod's instances lose the type
        // until a fresh compile lands. Declining here leaves the live build's record untouched,
        // exactly like the framework and dependency declines above; the caller compiles, as it
        // would have after the refusal. The owner's check stays for the pre-publication window
        // this snapshot cannot decide (no live fingerprint yet) and as the last line of defence.
        // A decline is always safe (a compile follows); a write that a refusal must undo is not.
        //
        // 🚨 #3583 — …and "would refuse" is now decided by MODULE VERSION COMPATIBILITY, not by the
        // fingerprint alone. A fingerprint that differs says the source MOVED. Whether these bytes
        // may still serve over it is the compatibility rule's answer: a MAJOR bump refuses; the
        // same MAJOR (or unknown versions) does not. The decline below therefore keeps the live
        // build in place exactly as before when one resolves here — but when NOTHING resolves on
        // this process and this mesh will not compile the type, compatible bytes are ADOPTED as
        // the last build the mesh holds (StaleAdopted) rather than leaving the type with no build
        // at all. Measured 2026-09-09: the refusal left Essentials/Email dead on every page for an
        // afternoon over a one-line CSS change.
        //
        // 🚨 #4208 — "ALREADY carries a live fingerprint" is asked through
        // NodeTypeSourceFingerprint.Establishes, not through `is { Length: > 0 }`. An EMPTY compile
        // input folds to a perfectly well-formed 16-character value, so a NodeType activated ahead
        // of the sources it declares — the import still in flight, its shared= library not written
        // yet — carries one that disagrees with EVERY producer. Read as a measurement it makes the
        // refusal look certain ("sources only ever move the live fingerprint further from a bundle
        // baked earlier"); it is not a measurement at all, and the premise that sentence rests on
        // does not hold for a set nobody has established. Measured on MeshWeaver.Reinsurance#204,
        // 2026-09-13: Reinsurance/AggregateSection declined here against e3b0c44298fc1c14, compiled
        // against 3 of 3 declared queries matching NO nodes, and parked. Deferring instead costs
        // nothing — the owner's own check (ApplyAdoptedSourceStamp) leaves the stamp request
        // standing and re-judges on the sources watcher's next publication.
        var store = hub.ServiceProvider.GetService<IAssemblyStore>() ?? NullAssemblyStore.Instance;
        //
        // 🚨 #4280 — and "established" now also means COMPLETE. The bundle names the paths it was
        // built from; while the live snapshot is short of any of them the install is still
        // writing, and a fingerprint taken over 8 of 14 files is not a measurement of staleness.
        // Same deferral as #4208's, one step further — the owner re-judges on the publication
        // that carries the last arrival.
        if (sourceFingerprint is { Length: > 0 } producerFingerprint
            && observed.CurrentSourceFingerprint is { Length: > 0 } liveFingerprint
            && NodeTypeCompilationHelpers.CanJudgeAdoption(
                producerFingerprint, liveFingerprint, observed.CurrentSourceVersions, sourcePaths,
                sourceIncludes, observed.CurrentSourceIncludes, moduleVersion, observed.CurrentModuleVersion)
            && !string.Equals(producerFingerprint, liveFingerprint, StringComparison.Ordinal))
        {
            var verdict = ModuleVersionCompatibility.Classify(moduleVersion, observed.CurrentModuleVersion);
            // Memex#668 — the bound is read BEFORE the decline line so EVERY judgement (within the
            // bound, past it, or with the bound disabled) prints the distance and the effective bound.
            var staleBound = StaleAdoptionBound.MaxMinorVersionsBehind(
                hub.ServiceProvider.GetService<Microsoft.Extensions.Configuration.IConfiguration>());
            var tooFarBehind = StaleAdoptionBound.Exceeds(
                moduleVersion, observed.CurrentModuleVersion, staleBound);
            var distance = StaleAdoptionBound.DescribeDistance(moduleVersion, observed.CurrentModuleVersion);
            var boundText = StaleAdoptionBound.DescribeBound(staleBound);
            // 🚨 MeshWeaver#9463 — a decline of EXACTLY these coordinates already judged on this
            // process is not judged again: every activation re-runs the on-demand adoption pass and
            // re-offers the same bundle to the same live sources (1,063 Warnings in 24 h on the
            // public instance). Nothing in the answer can differ until the live sources, the offer
            // or the held build moves, and each of those is in the key.
            var declineLedger = hub.ServiceProvider.GetService<NodeTypeAdoptionRefusalLog>();
            var declineKey = new StaleSourceDeclineKey(
                nodeTypePath, moduleVersion ?? string.Empty, producerFingerprint, liveFingerprint,
                observed.LatestAssemblyMvid ?? string.Empty);
            if (declineLedger?.IsRememberedStaleSourceDecline(declineKey) == true)
            {
                logger?.LogDebug(
                    "Prebuilt assembly for {NodeTypePath} DECLINED before writing (#2813): the bundle "
                    + "(module version {Offered}, source fingerprint {Producer}) was already declined on "
                    + "this process against the same live sources ({Live}) and the same held build — "
                    + "not re-judged until one of them moves (MeshWeaver#9463).",
                    nodeTypePath, ModuleVersionCompatibility.Display(moduleVersion), producerFingerprint,
                    liveFingerprint);
                return Observable.Return(SeedOutcome.DeclinedStaleSources);
            }
            // MeshWeaver#9045 — an offer OLDER than a build already verified on the live sources is
            // superseded, not stale: nothing is wrong and nothing is to be done, so it is said at
            // Debug and without the rebake advice (824 Warning lines in 6 h on the public
            // instance, one per boot per type, each telling the reader to act).
            if (IsSupersededOffer(observed, moduleVersion, liveFingerprint))
                logger?.LogDebug(
                    "Prebuilt assembly for {NodeTypePath} DECLINED before writing (#2813): the bundle "
                    + "(module version {Offered}, source fingerprint {Producer}) is older than the build "
                    + "already verified on the live sources ({Adopted}, {Live}) — superseded, nothing "
                    + "to do.",
                    nodeTypePath, ModuleVersionCompatibility.Display(moduleVersion), producerFingerprint,
                    ModuleVersionCompatibility.Display(observed.AdoptedModuleVersion), liveFingerprint);
            // 🚨 MeshWeaver#9463 — an offer AHEAD of the live source (its MAJOR.MINOR above the
            // synced source's) is not a stale bake: the bundle was published from a newer commit
            // than this instance's sync has landed (a sync held by a platform floor, or not yet
            // run). There is nothing to rebake; the offer waits for the sync, and the moved live
            // fingerprint that the sync brings is what re-judges it. Said at Information, without
            // the rebake advice — the sync record (_GitSync, lastSyncNote) is the loud place for a
            // held sync.
            else if (IsOfferAheadOfSyncedSource(moduleVersion, observed.CurrentModuleVersion))
                logger?.LogInformation(
                    "Prebuilt assembly for {NodeTypePath} DECLINED before writing (#2813): the bundle "
                    + "(module version {Offered}, source fingerprint {Producer}) is AHEAD of this "
                    + "instance's synced source (current {Current}, fingerprint {Live}) — the source "
                    + "sync has not landed that version here. Nothing to rebake: the offer waits for "
                    + "the sync and is judged again when the live sources move (MeshWeaver#9463).",
                    nodeTypePath, ModuleVersionCompatibility.Display(moduleVersion), producerFingerprint,
                    ModuleVersionCompatibility.Display(observed.CurrentModuleVersion), liveFingerprint);
            else
                logger?.LogWarning(
                    "Prebuilt assembly for {NodeTypePath} DECLINED before writing (#2813): the bundle "
                    + "records source fingerprint {Producer} but the live sources are {Live} (bundle "
                    + "module version {Adopted}, current {Current}: {Verdict}; {Distance}, {Bound}) — the "
                    + "owner would not verify the adoption, so the live build's coordinates are left in "
                    + "place. Rebake this package to adopt again.",
                    nodeTypePath, producerFingerprint, liveFingerprint,
                    ModuleVersionCompatibility.Display(moduleVersion),
                    ModuleVersionCompatibility.Display(observed.CurrentModuleVersion), verdict,
                    distance, boundText);
            // Memex#668 — a version-compatible bundle further behind the live source than the
            // stale-adoption bound is NOT adopted as the last build either: same MAJOR is not a
            // licence to serve an arbitrarily old program. The decline line above already names
            // the distance and the bound; WHETHER the bound changed anything is only known once
            // AfterStaleDeclineObserved has probed the live build and the compile path, so the
            // bound's own line is said there, at the level its consequence earns
            // (StaleBoundLogLevel — MeshWeaver#8744/#8745: said here unconditionally at Error, it
            // fired 741 times in five hours on one instance whose every decline was followed by a
            // compile of the current source, and nothing was ever unservable).
            return AfterStaleDeclineObserved(
                hub, workspace, store, observed, nodeTypePath, logger,
                onLiveBuildKept: () => declineLedger?.RememberStaleSourceDecline(declineKey),
                // Memex#668 — the refusal keeps its REASON: a same-MAJOR bundle past the bound is
                // not "MAJOR-incompatible", and the unservable diagnosis must not say it is.
                pastBound: verdict is not ModuleVersionVerdict.Incompatible && tooFarBehind
                    ? $"bundle module version {ModuleVersionCompatibility.Display(moduleVersion)} over current "
                      + $"{ModuleVersionCompatibility.Display(observed.CurrentModuleVersion)} is {distance}, "
                      + $"past the stale-adoption {boundText}"
                    : null,
                adoptAnyway: verdict is ModuleVersionVerdict.Incompatible || tooFarBehind
                    ? null
                    : () =>
                    {
                        logger?.LogWarning(
                            "Prebuilt assembly for {NodeTypePath}: no build resolves on this process "
                            + "and this mesh will not compile the type, so the version-compatible "
                            + "bundle ({Adopted} over {Current}) is ADOPTED as the last build this "
                            + "mesh holds — stale-but-serving (#3583). A bundle for framework "
                            + "{Framework} whose fingerprint matches lifts it.",
                            nodeTypePath, ModuleVersionCompatibility.Display(moduleVersion),
                            ModuleVersionCompatibility.Display(observed.CurrentModuleVersion),
                            NodeTypeCompilationHelpers.FrameworkVersion);
                        return Write(SeedOutcome.AdoptedStale);
                    });
        }

        // 🚨 MeshWeaver#10087/#10092 — the owner has ALREADY refused this offer, by module version,
        // and nothing that decided it has moved. A bundle with no fingerprint never reaches the
        // decline above, so it was uploaded, stamped and refused again on every re-check of a held
        // type: two node writes and a repeated Error each time, for the same answer. Declined
        // without a write; the record keeps the refusal it carries.
        var refusalBound = StaleAdoptionBound.MaxMinorVersionsBehind(
            hub.ServiceProvider.GetService<Microsoft.Extensions.Configuration.IConfiguration>());
        if (OwnerAlreadyRefused(observed, sourceFingerprint, moduleVersion, refusalBound))
        {
            logger?.LogDebug(
                "Prebuilt assembly for {NodeTypePath} DECLINED before writing: the owner already refused "
                + "a bundle of module version {Offered} without a source fingerprint over current source "
                + "{Current}, and neither version has moved. Nothing uploaded, nothing written.",
                nodeTypePath, ModuleVersionCompatibility.Display(moduleVersion),
                ModuleVersionCompatibility.Display(observed.CurrentModuleVersion));
            return Observable.Return(SeedOutcome.DeclinedAlreadyRefused);
        }

        // 🚨 #4208 — and say when the decline was DEFERRED rather than not reached. Without this
        // line an adoption over an unestablished live source set is indistinguishable in the log
        // from one whose fingerprints agreed, which is the same "a probe that cannot run must not
        // look like a probe that ran clean" rule the decline above is written to.
        if (sourceFingerprint is { Length: > 0 } deferred
            && observed.CurrentSourceFingerprint is { Length: > 0 } unjudged
            && !NodeTypeCompilationHelpers.CanJudgeAdoption(
                deferred, unjudged, observed.CurrentSourceVersions, sourcePaths,
                sourceIncludes, observed.CurrentSourceIncludes, moduleVersion, observed.CurrentModuleVersion)
            && !string.Equals(deferred, unjudged, StringComparison.Ordinal))
        {
            var notYetLive = NodeTypeCompilationHelpers.SourcePathsNotYetLive(
                sourcePaths, observed.CurrentSourceVersions);
            var includesNotYetLive = NodeTypeCompilationHelpers.SourceIncludesNotYetLive(
                sourceIncludes, observed.CurrentSourceIncludes);
            if (observed.CurrentSourceVersions is { Count: > 0 } && notYetLive.Count == 0
                && includesNotYetLive.Count > 0)
                logger?.LogWarning(
                    "Prebuilt assembly for {NodeTypePath}: the bundle records source fingerprint "
                    + "{Producer} and this mesh's live fingerprint is {Live}, but {Missing} of the "
                    + "{Declared} @@-include(s) the bundle was compiled with are not resolved as "
                    + "present here yet (#4280): {Paths}. An absent include is an arrival, not a "
                    + "move, so the bundle is ADOPTED and the owner defers its judgement until "
                    + "they land.",
                    nodeTypePath, deferred, unjudged, includesNotYetLive.Count, sourceIncludes!.Count,
                    string.Join(", ", includesNotYetLive.Take(6)) + (includesNotYetLive.Count > 6 ? ", …" : ""));
            else if (observed.CurrentSourceVersions is { Count: > 0 } partial && notYetLive.Count > 0)
                logger?.LogWarning(
                    "Prebuilt assembly for {NodeTypePath}: the bundle records source fingerprint "
                    + "{Producer} and this mesh's live fingerprint is {Live}, but the live set holds "
                    + "{LiveCount} source(s) and {Missing} of the {Declared} the bundle was built from "
                    + "have not landed here yet (#4280): {Paths}. That is an install still writing, "
                    + "not a disagreement about the source, so the bundle is ADOPTED and the owner "
                    + "defers its judgement until the last of them lands.",
                    nodeTypePath, deferred, unjudged, partial.Count, notYetLive.Count,
                    sourcePaths!.Count,
                    string.Join(", ", notYetLive.Take(6)) + (notYetLive.Count > 6 ? ", …" : ""));
            else
                logger?.LogWarning(
                    "Prebuilt assembly for {NodeTypePath}: the bundle records source fingerprint "
                    + "{Producer} and this mesh's live fingerprint is {Live}, but NOT ONE of the type's "
                    + "declared source queries has matched a node here yet (#4208). That is not a "
                    + "disagreement about the source, it is the absence of a source set to disagree "
                    + "with, so the bundle is ADOPTED and the owner defers its judgement until the "
                    + "sources land.",
                    nodeTypePath, deferred, unjudged);
        }

        // 🚨 #6038 — every gate passed; now ask whether the write would change anything worth a
        // version. Probed at LastCompiledVersion (the key the standing bytes were uploaded under),
        // never node.Version. A store that cannot answer reads as "no bytes", so the record is
        // replaced exactly as before — an unreadable store must never keep a type on bytes nobody
        // can load.
        return StandingBytesResolve(hub, store, observed, nodeTypePath, logger)
            .SelectMany(storeHasBytes =>
            {
                var judged = JudgeStandingBuild(
                    observed, storeHasBytes, ServedBuildIdentity.OfBytes(assemblyBytes), dependencies,
                    sourceFingerprint, moduleVersion,
                    liveDependencyIdOf: NodeTypeCompilationHelpers.DependencyIdResolverOf(hub),
                    liveToolchainId: NodeTypeCompilationHelpers.ProcessToolchainId);
                if (judged.Reason is not { } kept)
                    return Write(SeedOutcome.Adopted);
                // A REFUSAL (the held build outranks these bytes) is said at Information, naming
                // both versions. Unlike the no-op re-stamp below, it is the one line that explains
                // why a bundle that arrived was not adopted.
                if (judged.Refused)
                {
                    // 🚨 fb-692a83c7 — said ONCE per (type, held bytes, offered bytes) on this process,
                    // then at Debug: the same bundle re-offered to the same hold is not a new fact, and
                    // 908 identical lines a day buried the one that said a hold could not lift.
                    var incomingMvid = ServedBuildIdentity.OfBytes(assemblyBytes);
                    var first = hub.ServiceProvider.GetService<NodeTypeAdoptionRefusalLog>()
                        ?.FirstHeldBuildRefusal(nodeTypePath, observed.LatestAssemblyMvid, incomingMvid) ?? true;
                    logger?.Log(
                        first ? LogLevel.Information : LogLevel.Debug,
                        "Prebuilt assembly for {NodeTypePath} REFUSED: {Reason} (held module {Held}, "
                        + "bundle module {Incoming}). Nothing uploaded, nothing written; the held "
                        + "build keeps serving at record version {Version}{Repeat}",
                        nodeTypePath, kept,
                        ModuleVersionCompatibility.Display(HeldModuleVersion(observed)),
                        ModuleVersionCompatibility.Display(moduleVersion), node.Version,
                        first
                            ? ". Said once for these bytes on this process; a repeat offer of them is logged at Debug"
                            : " (repeat offer of the same bytes — reported once already)");
                    return Observable.Return(SeedOutcome.AlreadyServed);
                }
                // Debug, not Information: this is the no-op outcome — nothing uploaded, nothing
                // written — and it repeats for every adopted type on every bundle pass. Measured
                // 2026-10-26 over one hour of Loki: 147 lines/h on the build instance and 57 on
                // the public one, every one saying "the record already serves these exact bytes".
                // The outcome is still returned (SeedOutcome.AlreadyServed) and counted by the
                // caller's summary; the WRITE paths keep their Information line.
                logger?.LogDebug(
                    "Prebuilt assembly for {NodeTypePath} NOT re-stamped (#6038): {Reason}. Nothing "
                    + "uploaded, nothing written — the record stays at version {Version}",
                    nodeTypePath, kept, node.Version);
                return Observable.Return(SeedOutcome.AlreadyServed);
            });

        IObservable<SeedOutcome> Write(SeedOutcome onStamped)
        {
            // 🚨 ONE version, used twice. ApplyCompileSuccess documents why: the stamp must name
            // the SAME version the store upload used, or activation resolves a store key with no
            // bytes behind it, TryGetAssemblyPath misses, and the instance silently falls back
            // to the default configuration.
            var version = node.Version;
            // Set by the lambda on the run that produced the write; false when every run declined
            // (the hub began leaving between the upload and the write), so the caller is told the
            // truth — "not adopted" — rather than the ADOPTED line below over a write that no-opped.
            var stamped = false;
            // 🚨 #3703 — WHAT we stamped, captured on the same run that set `stamped`. The bake
            // sweep decides what to compile from a mesh-wide enumeration, which is a PROJECTION and
            // can answer with the record this write is replacing; this definition is the fact that
            // outranks it. Captured rather than recomputed so it is BY CONSTRUCTION the record the
            // owner received. See NodeTypeAdoptionRegistry.RecordAdopted.
            NodeTypeDefinition? stampedDefinition = null;
            // The owner refused this very offer between the read above and the write.
            var refusedMeanwhile = false;
            var bound = StaleAdoptionBound.MaxMinorVersionsBehind(
                hub.ServiceProvider.GetService<Microsoft.Extensions.Configuration.IConfiguration>());
            // The adopted bytes' identity, read once from the image in hand (#2471, #6831).
            var adoptedMvid = ServedBuildIdentity.OfBytes(assemblyBytes);

            return store
                .PutWithLocation(nodeTypePath, version, assemblyBytes, pdbBytes)
                .SelectMany(location =>
                {
                    MeshNode Apply(MeshNode? current)
                    {
                        // The LAST run decides: a write the owner refused as stale is run again
                        // on its newer record, and must not keep what the refused run set.
                        stamped = false;
                        stampedDefinition = null;
                        refusedMeanwhile = false;
                        var def = current?.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions);
                        if (current is null || def is null)
                            return current!;

                        // 🚨 #3129 — re-checked at the write itself: the store upload above is real
                        // I/O, and a shutdown that began during it must not land a stamp from a hub
                        // that is leaving. Returning the node unchanged makes Update a NO-OP (nothing
                        // is posted), so the record other generations read is exactly as it was.
                        if (hub.IsLeaving())
                        {
                            logger?.LogInformation(
                                "Prebuilt assembly for {NodeTypePath} NOT stamped: this hub began "
                                + "leaving during the upload (#3129) — the node is left as it was",
                                nodeTypePath);
                            return current;
                        }

                        // 🚨 Asked again at the write: the check before the upload read a record that
                        // may predate the owner's refusal of these bytes. Without this the re-run
                        // wrote the refused bundle over the refusal, to be refused once more.
                        if (OwnerAlreadyRefused(def, sourceFingerprint, moduleVersion, bound))
                        {
                            refusedMeanwhile = true;
                            return current;
                        }

                        stamped = true;
                        var retirePendingRelease = PendingReleaseWasSuperseded(def, nodeTypePath, location);
                        var adopted = def with
                        {
                            DispatchedBuildInputs = null,   // terminal ⇒ no compile in flight (#3390)
                            CompilationStatus = CompilationStatus.Ok,
                            CompilationError = null,
                            CompilationDiagnostics = null,
                            // #4469 — the import finding belongs to the FAILURE it explained; an
                            // adopted build is not that failure. Cleared wherever the error text
                            // and the diagnostics are (Copilot review).
                            CompilationImportRefusals = null,
                            LastCompileSucceededAt = DateTimeOffset.UtcNow,
                            LastCompiledVersion = version,
                            LatestAssemblyCollection = location.Collection,
                            LatestAssemblyPath = location.ContentPath,
                            // Retire a previous build's marker with the new coordinates. A replay
                            // of the SAME coordinates still owes its pending release, so keep it.
                            UnreleasedBuildPath = retirePendingRelease ? null : def.UnreleasedBuildPath,
                            UnreleasedBuildReason = retirePendingRelease ? null : def.UnreleasedBuildReason,
                            UnreleasedBuildFailureClass = retirePendingRelease ? null : def.UnreleasedBuildFailureClass,
                            // The adopted bytes' own identity (#2471), read from the image
                            // in hand — no file, no load. An adopted build is exactly the
                            // case where a path says least: several pods adopt the same
                            // bundle under the same key, and a replica that later serves a
                            // different build is invisible to a path comparison.
                            LatestAssemblyMvid = adoptedMvid ?? def.LatestAssemblyMvid,
                            CompiledFrameworkVersion = NodeTypeCompilationHelpers.FrameworkVersion,
                            // The bytes' platform RANGE, as the PRODUCER stated it — the floor is
                            // the build that compiled them, never this adopting process (policy
                            // platform-backwards-compatibility). Unknown stays unknown.
                            CompiledPlatformVersion = producerPlatformVersion,
                            PlatformCeiling = platformCeiling,
                            // The adopted build retires any standing FAILURE verdict, so
                            // the inputs it was formed from go with it (#1793) — exactly as
                            // ApplyCompileSuccess does. A token left behind would describe a
                            // verdict this node no longer holds.
                            FailedBuildInputs = null,
                            FailedPlatformVersion = null,
                            // 🚨 …and so does the finding that EXPLAINED it (#3903) — exactly as
                            // ApplyCompileSuccess clears it. Missed here, a type that failed once
                            // with a declared shared=@… query unmatched (its package not landed
                            // yet) and was then ADOPTED kept naming those queries as failed under
                            // CompilationStatus Ok + AdoptedVerified, while CompiledSources listed
                            // the very nodes they matched (Systemorph/MeshWeaver.Plugins#7548).
                            FailedSourceQueries = null,
                            // 🚨 The source snapshot is stamped BY THE OWNER, not here
                            // (#1834). The producer's own ticks are meaningless on this
                            // mesh (the bake writes zeros), so adoption asserts "these
                            // bytes correspond to the LIVE source set" — and only the
                            // owner knows that set. This write is CROSS-HUB: the lambda
                            // diffs against the MIRROR's snapshot, which predates the
                            // first-activation write of CurrentSourceVersions that this
                            // very subscribe triggers (InstallSourcesWatcher). Reading the
                            // field here therefore stamped CompiledSources = null under a
                            // non-empty CurrentSourceVersions — IsDirty — and the release
                            // request PackageInstaller issues one step later recompiled
                            // the type that had just been adopted. Requesting the stamp
                            // instead has no ordering to lose: whichever of the two writes
                            // lands second carries the owner's authoritative pair.
                            RequestedSourceStampAt = DateTimeOffset.UtcNow,
                            // 🚨 #2813 — WHAT the producer says these bytes were built
                            // from. The owner checks it against its own live source set
                            // when it fulfils the request above; it cannot be checked
                            // here, for the same cross-hub reason the request exists.
                            // Null (a legacy bundle) is carried as null, never as a
                            // match: the owner then records AdoptedUnverified rather
                            // than AdoptedVerified.
                            AdoptedSourceFingerprint = sourceFingerprint,
                            // #4280 — WHICH sources, so the owner can tell a live set that has
                            // not finished arriving from one that moved. Null (a producer that
                            // recorded no snapshot) is carried as null: the owner then judges on
                            // the fingerprint alone.
                            AdoptedSourcePaths = sourcePaths is { Count: > 0 }
                                ? sourcePaths.ToImmutableList()
                                : null,
                            // #4280 — and WHICH includes, so an included node still landing is an
                            // arrival to the owner and not a move.
                            AdoptedSourceIncludes = sourceIncludes is { Count: > 0 }
                                ? sourceIncludes.ToImmutableList()
                                : null,
                            // #3583 — the module version these bytes were released at, for the
                            // compatibility rule the owner applies when the source later moves.
                            // Null from a producer that recorded none is carried as null: the
                            // rule then answers UNKNOWN, which never refuses.
                            AdoptedModuleVersion = moduleVersion,
                            // #6831 — and the same version keyed to THESE bytes' identity, which
                            // (unlike AdoptedModuleVersion) a later local compile replaces and a
                            // delivery hold leaves alone. Unreadable bytes record no pair, so the
                            // served version reads as unknown rather than as a guess.
                            BuiltModuleVersion = adoptedMvid is null ? null : moduleVersion,
                            BuiltModuleVersionMvid = adoptedMvid,
                            // #9409 — likewise the producer's fingerprint, keyed to THESE bytes, so
                            // a later writer that names others cannot pass them off as its source.
                            BuiltSourceFingerprint = adoptedMvid is null ? null : sourceFingerprint,
                            BuiltSourceFingerprintMvid = adoptedMvid,
                            // #6832 — new bytes; the owner's stamp re-judges whether a hold stands
                            // and, if so, writes its own reason.
                            DeliveryHoldReason = null,
                            // The producer's dependency record (#1707 slice 2) — validated
                            // above; stamped so ongoing validity checks judge the adopted
                            // build like a locally-compiled one. Legacy bundles (null)
                            // leave any prior stamp untouched.
                            CompiledDependencies = dependencies is null
                                ? def.CompiledDependencies
                                : dependencies.ToImmutableSortedDictionary(
                                    kv => kv.Key, kv => kv.Value, StringComparer.Ordinal),
                        };
                        stampedDefinition = adopted;
                        return current with { Content = adopted };
                    }

                    IObservable<System.Reactive.Unit> StampWrite() => workspace
                        .GetMeshNodeStream(nodeTypePath)
                        .Update(Apply)
                        .Select(_ => System.Reactive.Unit.Default);

                    // 🚨 #5544 — THE ADOPTION STAMP IS A PUBLICATION, and it goes through the join
                    // point like the two compile stamps always did (#3478). It carries the same
                    // CompiledFrameworkVersion + assembly coordinates into the same shared record,
                    // so a replica that has not passed its own readiness validation re-keyed every
                    // record its bundles covered while the serving replicas — on another framework
                    // — lost their usable build: 168 adoptions per boot of the 9260 pod on memex,
                    // across five restarts, none of them ever Ready. Held while this process is
                    // provisional, released when its bake passes, discarded when it fails.
                    var admissionGate = hub.ServiceProvider.GetService<MeshPublicationGate>();
                    return (admissionGate is null
                            ? StampWrite().LastOrDefaultAsync().Select(_ => MeshAdmission.Unarmed)
                            : admissionGate.Offer($"prebuilt adoption stamp for {nodeTypePath}", StampWrite))
                        .Select(admission =>
                        {
                            // A HELD stamp is still an adoption THIS process may build its sweep on:
                            // the bytes are on the store under this framework's key, and the record
                            // it would write is exactly what the ledger below needs. Computed off the
                            // owner's snapshot this pass already decided on — the same lambda, never
                            // written — so the local ledger and the eventual release cannot describe
                            // two different stamps.
                            if (admission is MeshAdmission.Provisional)
                                Apply(node);
                            return admission;
                        });
                })
                .Select(admission =>
                {
                    if (admission is MeshAdmission.Refused)
                    {
                        logger?.LogInformation(
                            "Prebuilt assembly for {NodeTypePath} NOT stamped: this process failed "
                            + "its own readiness validation and publishes nothing into the shared "
                            + "record (#3478/#5544) — the record is left as the serving replicas wrote it",
                            nodeTypePath);
                        return SeedOutcome.NotSeeded;
                    }
                    if (refusedMeanwhile)
                    {
                        logger?.LogDebug(
                            "Prebuilt assembly for {NodeTypePath} DECLINED at the write: the owner refused "
                            + "a bundle of module version {Offered} without a source fingerprint while this "
                            + "one was uploaded. The record keeps the refusal.",
                            nodeTypePath, ModuleVersionCompatibility.Display(moduleVersion));
                        return SeedOutcome.DeclinedAlreadyRefused;
                    }
                    if (!stamped)
                        return SeedOutcome.NotSeeded;
                    // 🚨 #3703 — the ledger entry, written on the same branch as the ADOPTED line
                    // and never without it. `version` is the node version the write went over, so
                    // any later enumeration at or below it provably predates this stamp; anything
                    // above it contains this write or something newer, and then the enumeration is
                    // the better evidence. Absent registry (a host that registered none) simply
                    // loses the optimisation — the sweep compiles, as it does today.
                    if (stampedDefinition is { } written)
                        hub.ServiceProvider.GetService<NodeTypeAdoptionRegistry>()
                            ?.RecordAdopted(nodeTypePath, version, written);
                    if (admission is MeshAdmission.Provisional)
                        logger?.LogInformation(
                            "Prebuilt assembly ADOPTED for {NodeTypePath} at version {Version} "
                            + "(framework {Framework}, module version {Module}) — no compile needed; "
                            + "the shared record's stamp is HELD until this process passes its "
                            + "readiness validation (#5544), so the serving replicas keep their own build",
                            nodeTypePath, version, NodeTypeCompilationHelpers.FrameworkVersion,
                            ModuleVersionCompatibility.Display(moduleVersion));
                    else
                        logger?.LogInformation(
                            "Prebuilt assembly ADOPTED for {NodeTypePath} at version {Version} "
                            + "(framework {Framework}, module version {Module}) — no compile needed",
                            nodeTypePath, version, NodeTypeCompilationHelpers.FrameworkVersion,
                            ModuleVersionCompatibility.Display(moduleVersion));
                    return onStamped;
                });
        }
    }

    /// <summary>Whether the store resolves the standing build's OWN bytes on this process: the build
    /// the record names (<see cref="NodeTypeDefinition.LastCompiledVersion"/>, its content path and
    /// MVID, through <see cref="IAssemblyStore.TryGetBuildPath"/>), and — when the record names an
    /// MVID — a file whose MVID IS that one. A version-only hit is not enough: a version key can hold
    /// a sibling build, and keeping the record over bytes that are not its own would skip the upload
    /// the record needs. No recorded version, a miss, a different MVID, or a store that throws answers
    /// <c>false</c> — "replace", the direction that ends with bytes in place.</summary>
    private static IObservable<bool> StandingBytesResolve(
        IMessageHub hub, IAssemblyStore store, NodeTypeDefinition observed, string nodeTypePath, ILogger? logger)
        => observed.LastCompiledVersion is { } claimed && claimed >= 0
            ? store.TryGetBuildPath(nodeTypePath, claimed, observed.LatestAssemblyPath, observed.LatestAssemblyMvid)
                .Take(1)
                .SelectMany(path => string.IsNullOrEmpty(path)
                    ? Observable.Return(false)
                    : observed.LatestAssemblyMvid is not { Length: > 0 } named
                        ? Observable.Return(true)
                        // The MVID read is a blocking file/PE leaf — the shared Compile pool, as every
                        // other assembly-file read in the pipeline.
                        : (hub.ServiceProvider.GetService<IoPoolRegistry>()?.Get(IoPoolNames.Compile) ?? IoPool.Unbounded)
                            // atomic-blocking-leaf: one MVID read from one assembly file's PE header
                            .InvokeBlocking(_ => string.Equals(ServedBuildIdentity.OfFile(path), named, StringComparison.Ordinal)))
                .DefaultIfEmpty(false)
                .Catch<bool, Exception>(ex =>
                {
                    logger?.LogWarning(ex,
                        "Prebuilt assembly for {NodeTypePath}: the assembly store could not answer "
                        + "whether the standing build resolves here — adopting over it (#6038)",
                        nodeTypePath);
                    return Observable.Return(false);
                })
            : Observable.Return(false);

    /// <summary>
    /// The I/O half of <see cref="AfterStaleDecline"/>: probes the store for the live build the
    /// record claims and, when it does not resolve on this process, writes the dispatch through
    /// the owner (the same cross-hub <c>Update</c> the adoption itself would have used). A store
    /// that throws reads as "does not resolve" — an unreadable store must never keep a type parked
    /// on bytes nobody can load.
    /// </summary>
    /// <param name="hub">The calling hub.</param>
    /// <param name="workspace">The hub's workspace.</param>
    /// <param name="store">The assembly store to probe.</param>
    /// <param name="observed">The owner's current definition.</param>
    /// <param name="nodeTypePath">The type.</param>
    /// <param name="logger">Diagnostics.</param>
    /// <param name="onLiveBuildKept">MeshWeaver#9463 — called when the decline kept a live build
    /// that resolves here, the outcome the caller remembers so the same offer is not re-judged.</param>
    /// <param name="adoptAnyway">#3583 — what to do when NO build resolves here and this mesh
    /// will NOT compile the type (RequirePrebuilt, or a module partition nothing syncs): null
    /// means the bytes are incompatible and nothing can serve (Critical, unservable); otherwise
    /// the continuation adopts them as the last build the mesh holds.</param>
    /// <param name="pastBound">Memex#668 — when the bundle is refused because it is same-MAJOR but
    /// past the stale-adoption bound, the sentence naming both versions, the distance and the
    /// bound; null when the refusal (if any) is a MAJOR incompatibility.</param>
    private static IObservable<SeedOutcome> AfterStaleDeclineObserved(
        IMessageHub hub, IWorkspace workspace, IAssemblyStore store,
        NodeTypeDefinition observed, string nodeTypePath, ILogger? logger,
        Action onLiveBuildKept,
        string? pastBound,
        Func<IObservable<SeedOutcome>>? adoptAnyway)
    {
        var resolves = observed.LastCompiledVersion is { } claimed && claimed >= 0
            ? store.TryGetAssemblyPath(nodeTypePath, claimed)
                .Take(1)
                .Select(path => !string.IsNullOrEmpty(path))
                .Catch<bool, Exception>(ex =>
                {
                    logger?.LogWarning(ex,
                        "Prebuilt assembly for {NodeTypePath}: the assembly store could not answer "
                        + "whether the live build resolves here — treating it as absent",
                        nodeTypePath);
                    return Observable.Return(false);
                })
            : Observable.Return(true);

        // 🚨 #3583 — "can this mesh compile the type" is TWO facts, not one: the RequirePrebuilt
        // flag, and whether the type's partition tracks a source (the untracked-module gate the
        // compile watcher applies). A compile dispatched here on an untracked partition would park
        // with NO build behind it, which is the dead page. So the tracking answer is read here as
        // well, with the gate's own budget; an unreadable answer reads as UNTRACKED — the
        // direction that ends in a serving build.
        var compiles = RequirePrebuilt(hub.ServiceProvider)
            ? Observable.Return(false)
            : NodeTypeCompilationHelpers.PartitionTracksSources(hub, nodeTypePath)
                .Timeout(NodeTypeCompilationHelpers.OnDemandAdoptionBudget)
                .Catch<bool, Exception>(ex =>
                {
                    logger?.LogWarning(ex,
                        "Prebuilt assembly for {NodeTypePath}: whether the partition tracks a source "
                        + "could not be read — treating the type as one this mesh will not compile",
                        nodeTypePath);
                    return Observable.Return(false);
                });

        return resolves.CombineLatest(compiles, (r, c) => (LiveBuildResolvesHere: r, CanCompileLocally: c))
            .Take(1)
            .SelectMany(probe =>
        {
            var (liveBuildResolvesHere, canCompileLocally) = probe;
            var action = DecideAfterStaleDecline(
                observed, liveBuildResolvesHere, canCompileLocally,
                bundleAdoptable: adoptAnyway is not null);
            // Memex#668 / MeshWeaver#8744 — the bound's line, at the level its consequence earns.
            // Critical (unservable) is said by the Unservable case below with the bound's reason.
            if (pastBound is not null
                && StaleBoundLogLevel(observed, liveBuildResolvesHere, canCompileLocally) == LogLevel.Warning)
                logger?.LogWarning(
                    "Prebuilt assembly for {NodeTypePath} would have been adopted as a stale-but-serving "
                    + "build, but is NOT (Memex#668): {PastBound}. {Next}",
                    nodeTypePath, pastBound,
                    action is StaleDeclineAction.DispatchCompile
                        ? "A compile of the current source is dispatched instead."
                        : "The record is left as it is; a build of the current source lifts it.");
            switch (action)
            {
                case StaleDeclineAction.KeepLiveBuild:
                    // MeshWeaver#9463 — the one outcome that is remembered: the live build serves
                    // and nothing was written, so the same offer cannot be answered differently
                    // until a coordinate in the key moves.
                    onLiveBuildKept();
                    return Observable.Return(SeedOutcome.DeclinedStaleSources);
                case StaleDeclineAction.LeaveRecord:
                    return Observable.Return(SeedOutcome.DeclinedStaleSources);
                case StaleDeclineAction.AdoptBundle:
                    // A compatible bundle for THIS framework identity is in hand and the build the
                    // record names cannot be loaded here. Serving the bundle is a page; a Roslyn
                    // compile is a wait — see DecideAfterStaleDecline for the rule.
                    return adoptAnyway!();
                case StaleDeclineAction.Unservable when pastBound is not null:
                    logger?.LogCritical(
                        "Prebuilt assembly for {NodeTypePath} DECLINED on stale sources AND the live "
                        + "build it left in place does not resolve on this process ({Collection}/{Path}) "
                        + "AND this mesh will not compile it ({Key}=true, or the partition tracks no "
                        + "source) AND the bundle is too far behind its source to adopt (Memex#668): "
                        + "{PastBound}. NOTHING THIS PROCESS CAN DO WILL SERVE THE TYPE: publish a bundle "
                        + "of the current source for framework {Framework}, or bring this instance's "
                        + "sources onto the publication's commit.",
                        nodeTypePath, observed.LatestAssemblyCollection ?? "(null)",
                        observed.LatestAssemblyPath ?? "(null)", RequirePrebuiltConfigKey, pastBound,
                        NodeTypeCompilationHelpers.FrameworkVersion);
                    return Observable.Return(SeedOutcome.DeclinedStaleSourcesUnservable);
                case StaleDeclineAction.Unservable:
                    logger?.LogCritical(
                        "Prebuilt assembly for {NodeTypePath} DECLINED on stale sources AND the live "
                        + "build it left in place does not resolve on this process ({Collection}/{Path}) "
                        + "AND this mesh will not compile it ({Key}=true, or the partition tracks no "
                        + "source) AND the bundle's module version is INCOMPATIBLE with the current "
                        + "source (#3583). NOTHING THIS PROCESS CAN DO WILL SERVE THE TYPE: rebake and "
                        + "republish this package for framework {Framework}, or bring this instance's "
                        + "sources onto the publication's commit.",
                        nodeTypePath, observed.LatestAssemblyCollection ?? "(null)",
                        observed.LatestAssemblyPath ?? "(null)", RequirePrebuiltConfigKey,
                        NodeTypeCompilationHelpers.FrameworkVersion);
                    return Observable.Return(SeedOutcome.DeclinedStaleSourcesUnservable);
                case StaleDeclineAction.DispatchCompile:
                    break;
                default:
                    return Observable.Return(SeedOutcome.DeclinedStaleSources);
            }

            logger?.LogWarning(
                "Prebuilt assembly for {NodeTypePath}: the live build the decline left in place does "
                + "not resolve on this process ({Collection}/{Path} — a build of a replica that no "
                + "longer exists), so the record would have DANGLED with no compile dispatched. "
                + "Clearing the coordinates and dispatching a fresh compile of the live source.",
                nodeTypePath, observed.LatestAssemblyCollection ?? "(null)",
                observed.LatestAssemblyPath ?? "(null)");
            var dispatched = false;
            return workspace.GetMeshNodeStream(nodeTypePath)
                .Update(current =>
                {
                    var def = current?.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions);
                    if (current is null || def is null || hub.IsLeaving())
                        return current!;
                    // Re-decided on the owner's record at write time: a compile that landed or was
                    // dispatched between the probe and this write is left alone.
                    var fresh = AfterStaleDecline(
                        def, liveBuildResolvesHere: false, canCompileLocally: true,
                        NodeTypeCompilationHelpers.ModulesHashOf(hub));
                    if (fresh is null)
                        return current;
                    dispatched = true;
                    return current with { Content = fresh };
                })
                .Select(_ => dispatched
                    ? SeedOutcome.DeclinedStaleSourcesCompileDispatched
                    : SeedOutcome.DeclinedStaleSources);
        });
    }

    /// <summary>Whether known adopted coordinates supersede the pending release's content identity.</summary>
    internal static bool PendingReleaseWasSuperseded(
        NodeTypeDefinition definition, string nodeTypePath, AssemblyStoreLocation location)
    {
        // Legacy stores can omit coordinates. Unknown cannot prove a pending release obsolete.
        if (string.IsNullOrEmpty(definition.UnreleasedBuildPath)
            || string.IsNullOrEmpty(location.Collection) || string.IsNullOrEmpty(location.ContentPath))
            return false;
        var hash = NodeTypeBuildState.ContentHashOf(new NodeCompilationResult(
            location.LocalPath, [], Collection: location.Collection, ContentPath: location.ContentPath));
        return !NodeTypeBuildState.IsReusableAttempt(definition.UnreleasedBuildPath,
            $"{nodeTypePath}/{GraphNodeTypeNames.ReleaseSegment}", hash);
    }

    /// <summary>The no-op reservation handle for a host with no adoption registry (an older or
    /// minimal composition): the interlock is absent, never faked.</summary>
    private sealed class NoReservation : IDisposable
    {
        public static readonly NoReservation Instance = new();

        public void Dispose()
        {
            // Nothing reserved, nothing to release.
        }
    }
}
