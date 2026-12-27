using System.Collections.Immutable;
using System.Diagnostics;
using System.Net.Http;
using System.Reactive.Linq;
using System.Text.Json;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting;
using MeshWeaver.Hosting.Persistence.Parsers;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Plugin.Packaging;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// Fetches a plugin's PREBUILT assemblies from the registry instance and adopts them, so installing
/// a plugin does not cost a compile.
///
/// <para>This is the consuming half of the portal's <c>/api/plugins/bundles</c> surface. It runs
/// AFTER <see cref="PackageInstaller"/> has written the plugin's nodes — <see
/// cref="PrebuiltAssemblySeeder"/> re-keys each assembly under THIS instance's own node version, so
/// the node has to exist first. Running it before is not corrupting, it is merely a no-op: every
/// seed declines because the node is not yet a <c>NodeTypeDefinition</c>.</para>
///
/// <para><b>Adoption is never assumed.</b> The framework MVID is checked twice — once against the
/// index, to avoid downloading bytes this instance is obliged to refuse, and once per assembly
/// inside the seeder, which is the gate that actually holds. A declined bundle is a normal outcome
/// (the registry runs a different framework build), and the caller simply compiles as it does
/// today.</para>
///
/// <para>🚨 Reactive end-to-end — HTTP and zip reads run on the mesh's I/O pool, never a bare
/// <c>Observable.FromAsync</c>, and the <see cref="HttpClient"/> comes from
/// <see cref="IHttpClientFactory"/> when the host registered one. Mirrors
/// <see cref="RegistryPackageSource"/>.</para>
/// </summary>
public sealed class PluginBundleClient
{
    /// <summary>The bundle route prefix on the registry instance.</summary>
    public const string RoutePrefix = "/api/plugins/bundles";

    /// <summary>
    /// The registry-side configuration key naming the OCI host this registry pushes its bundle
    /// artifacts to — served as the index's <see cref="BundleIndex.ArtifactRegistry"/>
    /// (MeshWeaver#4123). The chart renders it from the instance's own <c>registry.host</c> when the
    /// instance hosts a registry, so the declaration is the registry record's, made once.
    /// </summary>
    public const string ArtifactRegistryConfigKey = "PluginBundles:ArtifactRegistry";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Shared fallback when no IHttpClientFactory is registered — HttpClient is designed to be
    // long-lived and shared; a per-call `new HttpClient()` leaks sockets. Immutable shared
    // resource, not a cache, so it does not fall under the no-static-state rule.
    // 🚨 No HttpClient.Timeout: that is a TOTAL-DURATION bound over the header stage, which puts
    // "is the registry answering?" back behind one clock that cannot say what it measured. Every
    // stage of a transfer is bounded by THIS client (see Receive) — on silence, and on size — so
    // the transport's own clock would only add a second, unnamed cut at 100 s.
    private static readonly HttpClient SharedHttp = new() { Timeout = Timeout.InfiniteTimeSpan };

    private readonly IMessageHub _hub;
    private readonly string _registryUrl;
    private readonly IObservable<string> _credential;
    private readonly IIoPool _httpPool;
    private readonly HttpClient _http;
    private readonly ILogger<PluginBundleClient>? _logger;

    // The count that proves the lane works (#1782 gap 4). Optional: a host that registers no
    // ledger loses the counting, never the fetching.
    private readonly BundleAdoptionLedger? _ledger;
    private readonly bool _requirePrebuilt;

    // A CLOSED type set (Doc/Architecture/ClosedTypeSet) adopts no database NodeType and compiles
    // none in its place, so a NodeType bundle has nothing to do here. Resolved once, like
    // _requirePrebuilt — both are image/deployment policy, not per-call state.
    private readonly bool _closedTypeSet;

    // ONE index read per client, shared by every package the install pass covers. PromiseSlot, not
    // a plain cached field: concurrent first callers share the single run, and a fault EVICTS so
    // the next caller retries rather than replaying a transient failure forever (#1369).
    // 🚨 The slot must hold a `pool.Run(...)` — HOT, replayed — never a cold `pool.Invoke(...)`
    // (#4528): a cold observable in the slot is re-subscribed, and therefore re-SENT, by every
    // package of a reconcile pass, so "one index read per client" was fourteen index reads per
    // pass, each paying the whole stall on its own. See SharedIndex.
    private readonly PromiseSlot<BundleIndex> _index = new();

    // The boot's progress recorder (what the boot page and memex-local show), when the host has one.
    private readonly BootProgress? _bootProgress;

    // What a module landing already READ about a bundle, so the NodeType adoption of the same
    // package does not download the same bytes again only to learn it ships no NodeTypes.
    private readonly BundleOfferingMemo? _offerings;

    // The platform LINE this process runs (BundleLine.RunningLine) — image policy, resolved once. Every
    // index this client reads is split by it, so no consumer of the index can pick another line's
    // module build (policy major-lines-run-separately, MeshWeaver.Plugins#5550).
    private readonly int? _runningLine;

    // `&line=<n>` for every registry request this client makes, or nothing when the line is unknown
    // (policy major-lines-run-separately, MeshWeaver.Plugins#5550). Same wire name as the package
    // listing's (PlatformLine.WireName).
    private string LineParameter => _runningLine is { } line
        ? $"&{PlatformLine.WireName}={line.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
        : "";

    /// <summary>
    /// How long any stage of a transfer may go SILENT before it is refused — the response start
    /// and the body alike. Defaults to <see cref="TransferStallBudget"/>; a test sets it low so a
    /// stalled socket is refused in seconds rather than minutes.
    /// </summary>
    internal TimeSpan StallBudget { get; init; } = TransferStallBudget;

    /// <summary>
    /// The largest body this client accepts, in bytes. Null (the default) re-establishes exactly
    /// the bound the buffering read used to carry, <see cref="HttpClient.MaxResponseContentBufferSize"/>
    /// — which streaming the body (#4549) had silently removed.
    /// </summary>
    internal long? MaxTransferBytes { get; init; }

    /// <summary>
    /// Where downloaded bundles are kept beside the registry's <c>ETag</c> for them, so the next
    /// fetch can be conditional. Defaults to <see cref="BundleBodyCache.DirectoryConfigKey"/>, else a
    /// directory under the temp path; a test sets its own.
    /// </summary>
    internal string? BundleCacheDirectory { get; init; }

    /// <summary>Where a download is spooled until its landing has read it. Defaults to the temp path; a
    /// test sets its own.</summary>
    internal string? BundleSpoolDirectory { get; init; }

    private SpooledBundle NewArchive() => SpooledBundle.Create(
        BundleSpoolDirectory ?? Path.GetTempPath(),
        ex => _logger?.LogWarning(ex,
            "Bundle downloads from {Registry} cannot be spooled to disk ({Cause}) — held in memory instead",
            _registryUrl, ex.Message));

    /// <summary>Creates the client.</summary>
    /// <param name="hub">Calling hub — supplies the I/O pool, the workspace the seeder writes
    /// through, and the assembly store the bytes land in.</param>
    /// <param name="registryUrl">Registry instance base URL, e.g.
    /// <c>https://memex.meshweaver.cloud</c>; a trailing slash is trimmed.</param>
    /// <param name="token">This installation's instance key (<c>mwi_…</c>), sent as
    /// <c>Authorization: Bearer</c>. The bundle routes fail closed, so an empty token gets 401.
    /// 🚨 A FIXED credential: use it only for one that does not expire. An exchanged sync token
    /// expires, and a client holding one is refused 401 on every later request (MeshWeaver#7790) —
    /// pass the credential SOURCE instead (<see cref="WithCredential"/>).</param>
    public PluginBundleClient(IMessageHub hub, string registryUrl, string? token = null)
        : this(hub, registryUrl, Observable.Return(token ?? ""))
    {
    }

    /// <summary>
    /// A client over a credential SOURCE that is read once PER REQUEST — the index read,
    /// each HTTP bundle download, and each OCI artifact pull.
    ///
    /// <para>🚨 MeshWeaver#7790: a bundle client lives as long as the pass that built it (a boot
    /// reconcile adopting dozens of bundles), and the credential is usually a short-lived exchanged
    /// token (<see cref="RegistryTokenResolver.Credential"/>). Captured once, the token expired
    /// mid-pass and every later download was refused 401 while the instance key was valid — the
    /// <c>FetchFailed (HTTP 401 …)</c> misses on <c>bundle_adoption</c>.</para>
    /// </summary>
    /// <param name="hub">Calling hub (I/O pool, workspace, assembly store).</param>
    /// <param name="registryUrl">Registry instance base URL; a trailing slash is trimmed.</param>
    /// <param name="credential">COLD; subscribed once per request, and its first value is presented
    /// as <c>Authorization: Bearer</c>. Empty → unauthenticated (the bundle routes answer 401).</param>
    /// <returns>The client.</returns>
    /// <remarks>A named factory, never a competing constructor: a second public constructor whose
    /// third parameter is a reference type would make the existing
    /// <c>new PluginBundleClient(hub, url, null)</c> ambiguous (CS0121).</remarks>
    public static PluginBundleClient WithCredential(IMessageHub hub, string registryUrl, IObservable<string> credential) =>
        new(hub, registryUrl, credential ?? throw new ArgumentNullException(nameof(credential)));

    private PluginBundleClient(IMessageHub hub, string registryUrl, IObservable<string> credential)
    {
        _hub = hub;
        _registryUrl = (registryUrl ?? "").TrimEnd('/');
        _credential = credential
            .Take(1)
            .Select(token => (token ?? "").Trim());
        _httpPool = hub.ServiceProvider.GetService<IoPoolRegistry>()?.Get(IoPoolNames.Http)
                    ?? IoPool.Unbounded;
        // The BUNDLE client, not the shared registry one: these are megabyte transfers off a slow
        // index and they need a budget measured in minutes, which a page-rendering caller must not
        // inherit. See InstanceRegistrationClient.BundleHttpClientName.
        _http = hub.ServiceProvider.GetService<IHttpClientFactory>()
            ?.CreateClient(InstanceRegistrationClient.BundleHttpClientName) ?? SharedHttp;
        _logger = hub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger<PluginBundleClient>();
        _ledger = hub.ServiceProvider.GetService<BundleAdoptionLedger>();
        // Deployment policy, resolved once: a require-prebuilt mesh turns every miss below into a
        // named early failure instead of a compile fallback. See RequirePrebuiltConfigKey.
        _requirePrebuilt = PrebuiltAssemblySeeder.RequirePrebuilt(hub.ServiceProvider);
        _closedTypeSet = hub.ServiceProvider.IsClosedTypeSet();
        _bootProgress = hub.ServiceProvider.GetService<BootProgress>();
        _offerings = hub.ServiceProvider.GetService<BundleOfferingMemo>();
        _runningLine = BundleLine.RunningLine(hub.ServiceProvider);
        _bodyCache = new Lazy<BundleBodyCache>(() => new BundleBodyCache(
            BundleCacheDirectory
            ?? hub.ServiceProvider.GetService<IConfiguration>()?[BundleBodyCache.DirectoryConfigKey]
            ?? Path.Combine(Path.GetTempPath(), "mw-bundle-client"),
            BundleBodyCache.DefaultMaxBytes));
    }

    private readonly Lazy<BundleBodyCache> _bodyCache;

    /// <summary>What the registry advertises: the framework its assemblies were built against, and
    /// the bundles it can serve.</summary>
    /// <param name="FrameworkMvid">The registry's resolved framework build identity — the whole
    /// compatibility proof, compared EXACTLY.</param>
    /// <param name="Bundles">What it can serve.</param>
    /// <param name="Architecture">The portable RID that identity belongs to (#1751), or null from a
    /// registry that predates the link. 🚨 Never a second gate — the identity already folds the
    /// architecture in (the amd64 and arm64 variants of one image resolve DIFFERENT identities). It
    /// exists so a decline can name the lane: without it an arm64 install can only be told "not
    /// adoptable" and #1728 stays invisible, which is precisely how it stayed invisible.</param>
    public sealed record BundleIndex(
        string? FrameworkMvid, IReadOnlyList<BundleRef> Bundles, string? Architecture = null)
    {
        /// <summary>
        /// 🚨 The OCI registry host THIS registry declares as its artifact registry — the one host,
        /// besides its own, to which a consumer presents the instance key it holds for this
        /// registry (MeshWeaver#4123, <see cref="ArtifactKeyTarget"/>). Index-level and written by
        /// the registry itself (its own <c>registry.host</c>, rendered into its config), never by a
        /// publisher: a bundle entry's <see cref="BundleRef.Artifact"/> names where the bytes ARE,
        /// and that alone never earns the key. Null from a registry that declares none — every
        /// artifact on another host then takes the HTTP bundle route instead, keyless toward it.
        /// An INIT property, not a fourth primary-constructor parameter: adding one replaces a
        /// public record's constructor signature and is a binary break across the fleet.
        /// </summary>
        public string? ArtifactRegistry { get; init; }

        /// <summary>
        /// 🚨 The MODULE entries the registry advertised that were built for ANOTHER platform line,
        /// and are therefore not in <see cref="Bundles"/> (<see cref="BundleLine"/>, policy
        /// <c>major-lines-run-separately</c>). Set by the client when it reads the index — never by
        /// the registry — so a package whose only builds are another line's is reported as exactly
        /// that, rather than as "not advertised". Empty for an index nobody split.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public IReadOnlyList<ForeignLineBundle> ForeignLine { get; init; } = [];
    }

    /// <summary>One servable bundle.</summary>
    /// <param name="Plugin">The plugin/package id.</param>
    /// <param name="Version">The served version.</param>
    /// <param name="Url">Absolute download URL.</param>
    /// <param name="Module">The compiled module the bundle carries (its entry-assembly name), or
    /// null for a NodeType-only bundle (#1664). Additive: an older registry simply omits it.</param>
    /// <param name="MinMeshVersion">The module's declared platform FLOOR — surfaced on the index
    /// so a consumer can say what the bundle claims ("declares platform ≥ X; running Y") before
    /// downloading it — and so the update decision can HOLD a bundle whose floor is above the
    /// running platform without downloading a byte (policy <c>package-min-mesh-version</c>,
    /// <see cref="ModuleUpdateDecision"/>'s <c>floorHold</c>). Null = none.</param>
    public sealed record BundleRef(
        string Plugin, string Version, string Url, string? Module = null,
        string? MinMeshVersion = null)
    {
        /// <summary>
        /// 🚨 The framework identity the registry states THIS bundle's MODULE bytes were built
        /// against — the producer's value, recorded when the bytes were shelved
        /// (<c>ModulePublish.Accepted.FrameworkMvid</c> → <c>ModuleLandingService.ShelveModule</c>)
        /// and surfaced here so a consumer can tell a REBUILD from a no-op without downloading a
        /// byte (Plugins#931).
        ///
        /// <para>Distinct from <see cref="BundleIndex.FrameworkMvid"/>, which is the registry's own
        /// bake identity and governs the NodeType lane. A module is not baked by the registry: it
        /// arrives from the CI of the repo that owns it, so its identity is per BUNDLE and the
        /// index-level one says nothing about it. <see cref="ModuleUpdateDecision"/> compares this
        /// against <see cref="ModuleActivationEntry.FrameworkMvid"/>.</para>
        ///
        /// <para>Null from a registry that predates this field, or for a module whose producer
        /// recorded no identity — read as "unknown", never as "matches".</para>
        ///
        /// <para>An INIT property, not a sixth primary-constructor parameter: adding one replaces a
        /// public record's constructor signature and is a binary break across the fleet (the same
        /// rule <c>BundleReader.AssemblyRef.SourceFingerprint</c> follows).</para>
        /// </summary>
        public string? FrameworkMvid { get; init; }

        /// <summary>
        /// The digest-addressed OCI reference of this bundle in the fleet's registry —
        /// <c>cr.meshweaver.cloud/plugins/&lt;source&gt;/&lt;package&gt;@sha256:…</c> — when the
        /// registry has pushed it there (<c>Doc/Architecture/PluginBundlesInTheRegistry</c>). With
        /// one, the bytes are fetched from the OCI registry by digest and verified against it; with
        /// null (a registry that has not pushed this bundle, or predates the field) the HTTP route
        /// <see cref="Url"/> is taken exactly as before. Additive, an INIT property for the same
        /// binary-compatibility reason as <see cref="FrameworkMvid"/>.
        /// </summary>
        public string? Artifact { get; init; }
    }

    /// <summary>
    /// Reads the registry's bundle index. Emits an empty index rather than throwing when the
    /// registry does not serve bundles (404) — an older registry is a reason to compile, not an
    /// error to surface to a user installing a plugin.
    /// </summary>
    public IObservable<BundleIndex> FetchIndex() =>
        _credential.SelectMany(token => _httpPool.Invoke(ct => ReadIndex(token, ct)));

    /// <summary>
    /// The one index read every package of this client shares — cold at the call site, hot and
    /// replayed once subscribed. A fault evicts the slot, so the NEXT package asks again; a
    /// success is answered from the replay for the rest of the pass.
    /// </summary>
    /// <summary>
    /// The index snapshot this client's adoptions read (<see cref="SharedIndex"/>) — for a caller
    /// that PLANS from the index and then calls <see cref="Adopt"/>, so the bundle it plans for is
    /// the bundle the adoption downloads. Planning from a fresh <see cref="FetchIndex"/> instead
    /// could see a rebake that the shared snapshot, already read by an earlier lane of the pass,
    /// does not.
    /// </summary>
    internal IObservable<BundleIndex> PassIndex() => SharedIndex();

    // A held promise is answered from its replay with NO credential read — nothing is sent, so
    // nothing needs one. Only a miss resolves a credential (read live, per #7790) and creates the
    // promise; concurrent misses still share one run through the slot.
    private IObservable<BundleIndex> SharedIndex() =>
        Observable.Defer(() => _index.TryGet(out var held)
            ? held
            : _credential.SelectMany(token =>
                _index.GetOrCreate(() => _httpPool.Run(ct => ReadIndex(token, ct)))));

    private async Task<BundleIndex> ReadIndex(string token, CancellationToken ct)
    {
        // 🚨 The index is asked IN THIS INSTANCE'S LANE, exactly as the download route has been
        // asked since #1751 — and until #3768 it was not, which is what made the download
        // route's lane-awareness unreachable. The registry answered with its OWN bake identity,
        // <see cref="Adopt"/> compared that once and declined the whole index, and no package
        // was ever requested. Measured twice on the fleet's own portals (2026-09-09 and
        // 2026-09-11, a different identity pair each time): 25 attempts, 0 adopted, 25
        // FrameworkDeclined, while the publication sealed for the consumer's identity sat on
        // the share the registry mounts. A registry that holds nothing for this lane still
        // answers with its own identity, so the decline — and its cost argument — is unchanged
        // in exactly the case it is right.
        var url = $"{_registryUrl}{RoutePrefix}/index.json"
                  + $"?identity={Uri.EscapeDataString(PrebuiltAssemblySeeder.LiveFrameworkMvid)}"
                  + $"&arch={Uri.EscapeDataString(ReleaseArchitecture.Live)}"
                  // 🚨 …and its platform LINE (MeshWeaver.Plugins#5550): the registry keeps one shelf per
                  // line and answers with this line's heads and fallbacks only. The split below stays
                  // as defence in depth, for a registry that predates the parameter and ignores it.
                  + LineParameter;
        using var request = Request(token, HttpMethod.Get, url);
        // 🚨 Bounded at every stage like the bundle itself (#4528). The index is small, but the
        // stall that took the fleet's reconcile down was THIS request — the registry accepting the
        // connection and never beginning a response — and a buffered `SendAsync(request, ct)`
        // left that to the transport pipeline, whose attempt timeout retries inside a budget that
        // cannot hold the retry and whose event names neither the route nor the stage.
        var receipt = await Receive(request, "Bundle index", SpooledBundle.InMemory, ct).ConfigureAwait(false);

        if (receipt.Status == System.Net.HttpStatusCode.NotFound)
            return new BundleIndex(null, []);

        using var text = new StreamReader(receipt.Archive.FromStart(), System.Text.Encoding.UTF8);
        var json = await text.ReadToEndAsync(ct).ConfigureAwait(false);
        if (!receipt.IsSuccess)
            // Carries the status (see RegistryResponseException): the index read shares the
            // registry's availability, so a caller deciding whether to re-ask must be able to
            // tell a refusal from a transient 5xx without reading the message text.
            throw new RegistryResponseException(receipt.Status,
                $"Bundle index fetch failed ({(int)receipt.Status}): {json}");

        var served = JsonSerializer.Deserialize<BundleIndex>(json, Json) ?? new BundleIndex(null, []);
        // 🚨 Split by platform LINE before anything picks from it (BundleLine, MeshWeaver.Plugins#5550):
        // the registry lists every generation its shelf holds, newest version first, whatever line it
        // was built for, and every consumer of this index takes a package's FIRST entry.
        var split = BundleLine.Split(served, _runningLine);
        var index = served with { Bundles = split.Kept, ForeignLine = split.Foreign };
        if (!split.Foreign.IsEmpty)
            _logger?.LogInformation(
                "Bundle index from {Registry}: {Count} module bundle(s) were built for another platform line "
                + "and are not offered to this process (line {Line}, policy major-lines-run-separately): {Foreign}",
                _registryUrl, split.Foreign.Length, _runningLine,
                string.Join("; ", split.Foreign.Select(f => f.Describe())));
        if (split.Inferred > 0)
            _logger?.LogInformation(
                "Bundle index from {Registry}: {Count} module bundle(s) state neither a framework identity nor a "
                + "platform floor; they are read as line {Line} from the registry's own line (or as the legacy "
                + "shared line when the registry states none)",
                _registryUrl, split.Inferred, _runningLine);
        // The index's own measurement — one line per pass per registry, so the next "the registry
        // is slow" question is answered by the log rather than by a month-old comment.
        _logger?.LogInformation(
            "Bundle index from {Registry}: {Bytes} byte(s) in {Elapsed} ms, {Count} bundle(s) "
            + "advertised on {Identity}/{Architecture}",
            _registryUrl, receipt.Archive.Length, (long)receipt.Elapsed.TotalMilliseconds,
            index.Bundles?.Count ?? 0, PrebuiltAssemblySeeder.LiveFrameworkMvid,
            ReleaseArchitecture.Live);
        return index;
    }

    /// <summary>
    /// Fetches <paramref name="pluginId"/>'s bundle and seeds every assembly in it.
    ///
    /// <para>🚨 The version comes from the registry's own INDEX, never from the caller's install
    /// record. The record's <c>ReleasedVersion</c> is written by the installer AFTER the module's
    /// <c>manifest.lock</c> arrives, so at the moment an install would ask for a bundle it is
    /// routinely absent — asking with it would make this a permanent silent no-op. The serving
    /// instance is authoritative about which version it can serve anyway.</para>
    ///
    /// <para>Emits how many assemblies were ADOPTED — zero is a normal, non-error outcome meaning
    /// the caller should compile. Cold: nothing is fetched until Subscribe.</para>
    /// </summary>
    public IObservable<int> Adopt(string pluginId) =>
        _closedTypeSet ? AdoptNothingOnAClosedTypeSet(pluginId) : AdoptFromRegistry(pluginId);

    /// <summary>
    /// 🚨 Adopts <paramref name="pluginId"/>'s bundle from the registry's SEALED download
    /// (<see cref="SealedBundleUrl"/>) — the route a NodeType held for a bundle needs, because the
    /// ordinary route cannot lift its hold on the registry's own lane.
    ///
    /// <para><b>Why the ordinary route is not enough</b> (fb-692a83c7, measured 2026-11-30 on the
    /// build instance). A consumer that shares the registry's framework identity is served the
    /// registry's OWN build of each NodeType, which carries no source fingerprint and the module
    /// version the REGISTRY built it at. A <c>StaleAdopted</c> hold lifts only on a bundle whose
    /// fingerprint equals the consumer's live source (<c>PrebuiltAssemblySeeder.HeldBuildOutranks</c>),
    /// so every <c>Hosting/*</c> type there was refused on every pass — 908 refusals in 24 h of a
    /// fingerprint-less 4.5.59/4.5.61 bundle — while the bake sealed for that identity sat on the
    /// registry's share. The sealed download serves exactly that bake, fingerprints included.</para>
    ///
    /// <para>Emits the number of assemblies adopted, or <c>null</c> when the registry served no sealed
    /// bundle (a 404: nothing sealed lists the package, or a registry that predates the route), so the
    /// caller can fall back to <see cref="Adopt"/>. A served bundle is judged by the same per-assembly
    /// gates as every adoption; a fingerprint that still disagrees is refused by name and the hold
    /// stands. Cold.</para>
    /// </summary>
    /// <param name="pluginId">The package.</param>
    /// <param name="version">The version the index advertises for it.</param>
    public IObservable<int?> AdoptSealed(string pluginId, string version) =>
        _closedTypeSet
            ? Observable.Return<int?>(null)
            : DownloadOverHttpAt(pluginId, version, SealedBundleUrl(pluginId, version), sealedDownload: true)
                .SelectMany(result => result.Bytes is null
                    ? Observable.Return<int?>(null)
                    : SeedAll(pluginId, result.Bytes).Select(adopted => (int?)adopted));

    /// <summary>
    /// 🚨 <b>A closed type set has nothing to adopt, and that is not a miss.</b> The seeder already
    /// refuses every NodeType on such a process (<c>PrebuiltAssemblySeeder.SeedDetailed</c> answers
    /// <c>NotSeeded</c>), and the activation path compiles none in its place — the type set is the
    /// image's. Fetching the bundle anyway and counting "adopted 0/N" made every NodeType package a
    /// MISS, so <c>bundle_adoption</c> on the control instance read Degraded for ever ("Edu: adopted
    /// only 0/12 — the rest compile here") while nothing was compiled there at all. The attempt is
    /// recorded as <see cref="BundleAdoptionKind.NotApplicable"/>, naming the policy — never as
    /// <see cref="BundleAdoptionKind.NothingToAdopt"/>, since nothing was read and nothing may be
    /// claimed about what the package carries — and nothing is downloaded: the bytes could only ever
    /// be declined.
    /// </summary>
    private IObservable<int> AdoptNothingOnAClosedTypeSet(string pluginId) =>
        Observable.Defer(() =>
        {
            _logger?.LogInformation(
                "Bundle for {Plugin}: not fetched — {Key}=true, so this process adopts no database "
                + "NodeType and compiles none in its place", pluginId, ClosedTypeSet.ConfigKey);
            _ledger?.Record(new BundleAdoptionOutcome(
                pluginId, BundleAdoptionKind.NotApplicable, _registryUrl,
                Reason: $"{ClosedTypeSet.ConfigKey}=true — this process adopts no database NodeType "
                        + "and compiles none in its place"));
            return Observable.Return(0);
        });

    private IObservable<int> AdoptFromRegistry(string pluginId) =>
        SharedIndex()
            .Take(1)
            .SelectMany(index =>
            {
                // Compared ONCE, before any download: every assembly this registry serves came out
                // of one bake, so a framework mismatch means every bundle here would be declined.
                // Fetching them anyway would be pure waste on every boot of a consumer running a
                // different build.
                if (PrebuiltAssemblySeeder.DeclineReason(index.FrameworkMvid) is { } reason)
                {
                    // 🚨 The reason names the LANE, not only the opaque hashes (#1751/#1728). The
                    // framework identity folds the architecture in, so an arm64 install reading an
                    // amd64-baked registry sees two unrelated-looking hashes and no way to tell
                    // "incompatible framework" from "no arm64 lane was ever published" — which is
                    // exactly why the arm64 lane went unnoticed. Naming both architectures makes the
                    // miss diagnosable from one log line.
                    _logger?.LogInformation(
                        "Prebuilt assemblies at {Registry} are not adoptable: {Reason} — {Consequence}. "
                        + "The registry bakes {RegistryArchitecture}; this instance is "
                        + "{LiveArchitecture}. Adoption needs a bake published for THIS lane; "
                        + "re-publishing another lane's bytes under this identity is never the fix.",
                        _registryUrl, reason, MissConsequence("compiling"),
                        index.Architecture ?? "(an architecture it does not state)",
                        ReleaseArchitecture.Live);
                    return Miss(pluginId, BundleAdoptionKind.FrameworkDeclined, reason);
                }

                var bundle = index.Bundles?.FirstOrDefault(b =>
                    string.Equals(b.Plugin, pluginId, StringComparison.OrdinalIgnoreCase));

                if (bundle is null
                    && BundleLine.OnlyForeign(index.ForeignLine, pluginId, _runningLine) is { } foreignOnly)
                {
                    _logger?.LogWarning("Bundle for {Plugin}: {Reason}", pluginId, foreignOnly);
                    return Miss(pluginId, BundleAdoptionKind.NotAdvertised, foreignOnly);
                }

                if (bundle is null)
                {
                    return NotAdvertised(pluginId, index);
                }

                // 🚨 The module landing of this very package read this very bundle minutes ago and
                // found it declares nothing to adopt (BundleOfferingMemo). Measured on a local Mac
                // instance 2026-11-09: every module-only package was downloaded TWICE per pass —
                // once to land its module, once more here to learn "declares no NodeTypes" — e.g.
                // AzureFoundry, 22,988,649 bytes, 22.0 s and again 22.4 s. Same request (this
                // process's identity and architecture, the same version), same answer.
                if (_offerings?.NothingToAdopt(_registryUrl, pluginId, bundle.Version, bundle.FrameworkMvid) is { } offering)
                {
                    _logger?.LogInformation(
                        "Bundle for {Plugin}@{Version} declares no NodeTypes ({Offering}) — known from "
                        + "its module landing in this process, so it is not downloaded again; nothing to "
                        + "adopt, and nothing is compiled here in its place", pluginId, bundle.Version, offering);
                    return Nothing(pluginId, $"the package ships {offering}, no NodeTypes");
                }

                return Download(pluginId, bundle, index)
                    .SelectMany(result => result.Bytes is null
                        ? Miss(pluginId, result.Kind, result.Reason)
                        : SeedAll(pluginId, result.Bytes));
            });

    /// <summary>
    /// 🚨 <b>The shipped bytes of <paramref name="pluginId"/>'s NodeTypes, WITHOUT adopting them</b>
    /// (MeshWeaver#6052 ask 2) — the read half <see cref="RegistryShippedBuildSource"/> re-lands under
    /// a record's existing key when this pod's store lacks the bytes that record names.
    ///
    /// <para>Same index, same download route (OCI artifact by digest, else HTTP), same gate as
    /// <see cref="Adopt"/>: the bundle's compatibility key and platform range
    /// (policy <c>platform-backwards-compatibility</c>) — never an exact build identity. Unlike
    /// <see cref="Adopt"/> it writes NOTHING: no record stamp, no store upload, no ledger entry — the
    /// caller decides, by MVID, whether these bytes are the build its record names. Emits the empty
    /// list on every miss (logged); never faults.</para>
    /// </summary>
    /// <param name="pluginId">The package whose bundle carries the NodeTypes.</param>
    public IObservable<IReadOnlyList<ShippedBuild>> FetchShippedBuilds(string pluginId) =>
        SharedIndex()
            .Take(1)
            .SelectMany(index =>
            {
                if (PrebuiltAssemblySeeder.DeclineReason(index.FrameworkMvid) is { } reason)
                {
                    _logger?.LogInformation(
                        "Shipped builds of {Plugin}: {Registry} serves no compatible lane ({Reason})",
                        pluginId, _registryUrl, reason);
                    return Observable.Return<IReadOnlyList<ShippedBuild>>([]);
                }
                var bundle = index.Bundles?.FirstOrDefault(b =>
                    string.Equals(b.Plugin, pluginId, StringComparison.OrdinalIgnoreCase));
                if (bundle is null)
                {
                    _logger?.LogInformation(
                        "Shipped builds of {Plugin}: {Registry} does not advertise it on {Identity}/{Architecture}{Foreign}",
                        pluginId, _registryUrl, PrebuiltAssemblySeeder.LiveFrameworkMvid, ReleaseArchitecture.Live,
                        BundleLine.OnlyForeign(index.ForeignLine, pluginId, _runningLine) is { } foreignOnly
                            ? " — " + foreignOnly : "");
                    return Observable.Return<IReadOnlyList<ShippedBuild>>([]);
                }
                var origin = $"{_registryUrl} {pluginId}@{bundle.Version}";
                var exact = PrebuiltAdoptionPolicy.Resolve(_hub.ServiceProvider) == VersionStrictness.Exact;
                return Download(pluginId, bundle, index)
                    .SelectMany(result => result.Bytes is null
                        ? Observable.Return<IReadOnlyList<ShippedBuild>>([])
                        : result.Bytes.Reading(archive => _httpPool.InvokeBlocking(ct => ShippedBuildsOf(
                            BundleReader.Read(archive.FromStart(), null, ct), origin, _logger, exact))));
            })
            .Catch((Exception ex) =>
            {
                _logger?.LogWarning(ex,
                    "Shipped builds of {Plugin} from {Registry} could not be read — {Cause}",
                    pluginId, _registryUrl, ex.Message);
                return Observable.Return<IReadOnlyList<ShippedBuild>>([]);
            });

    /// <summary>
    /// The compatible payloads of a read bundle as <see cref="ShippedBuild"/>s, or none when the
    /// bundle's compatibility key or platform range declines (policy
    /// <c>platform-backwards-compatibility</c>) — the same rule every adoption applies, never an
    /// exact build identity.
    /// </summary>
    /// <param name="read">The bundle as <see cref="BundleReader.Read(byte[])"/> returns it.</param>
    /// <param name="origin">Where the bundle came from, carried for the log line.</param>
    /// <param name="logger">Logger for a whole-bundle decline.</param>
    internal static IReadOnlyList<ShippedBuild> ShippedBuildsOf(
        (BundleReader.Manifest? Manifest, IReadOnlyList<BundleReader.Payload> Assemblies) read, string origin,
        ILogger? logger, bool exact = false)
        => ShippedBuildsOf(read, origin, logger,
            PrebuiltAssemblySeeder.LiveFrameworkMvid, PrebuiltAssemblySeeder.LivePlatformVersion, exact);

    /// <summary>The shipped builds of a read bundle
    /// against an explicit live key and platform build - the seam the update scenarios drive.</summary>
    internal static IReadOnlyList<ShippedBuild> ShippedBuildsOf(
        (BundleReader.Manifest? Manifest, IReadOnlyList<BundleReader.Payload> Assemblies) read, string origin,
        ILogger? logger, string liveKey, string? livePlatformVersion, bool exact = false)
    {
        var (manifest, assemblies) = read;
        if (manifest is null)
            return DeclinedWhole("the bundle has no readable manifest");
        if (PrebuiltAssemblySeeder.DeclineReason(
                manifest.FrameworkMvid, null, manifest.PlatformCeiling, liveKey, livePlatformVersion) is { } reason)
            return DeclinedWhole(reason);

        // Same compatibility key, inside the ceiling. A producer NEWER than the running build, or one
        // the manifest does not name (MeshWeaver#10011), is not judged on a version: each payload is
        // measured (types and members, against the running process) and only those that link are
        // returned. Exact (Modules:VersionStrictness) keeps the plain decline of a newer producer.
        var live = new PrebuiltAdoptionPolicy.Live(liveKey, livePlatformVersion, RequirePrebuilt: false);
        var decision = PrebuiltAdoptionPolicy.Decide(
            exact ? VersionStrictness.Exact : VersionStrictness.Family, CandidateOf(manifest), live);
        if (!decision.Adopts)
            return DeclinedWhole(decision.Reason);

        var closure = PrebuiltAdoptionPolicy.ClosureOf(manifest);
        var surface = RunningSurface();
        var linked = new List<ShippedBuild>();
        foreach (var a in assemblies)
        {
            var verdict = PrebuiltAdoptionPolicy.Measure(decision, a.Assembly, a.NodePath, closure, surface, live);
            if (verdict.Adopts)
                linked.Add(new ShippedBuild(a.NodePath, a.Assembly, a.Pdb, origin));
            else
                logger?.LogWarning(
                    "Shipped build {NodePath} from {Origin} (platform {Producer}, running {Running}) not used: "
                    + "{Reason}",
                    a.NodePath, origin, manifest.ProducerPlatformVersion ?? "(not stated)",
                    livePlatformVersion, verdict.Reason);
        }
        return linked;

        IReadOnlyList<ShippedBuild> DeclinedWhole(string why)
        {
            logger?.LogInformation("Shipped builds from {Origin} declined whole: {Reason}", origin, why);
            return [];
        }
    }

    /// <summary>The bundle as <see cref="PrebuiltAdoptionPolicy"/> sees it. No release marker is
    /// consulted: every caller has already established the compatibility key.</summary>
    private static PrebuiltAdoptionPolicy.Candidate CandidateOf(BundleReader.Manifest manifest) =>
        new(manifest.FrameworkMvid, null, manifest.Module?.MinMeshVersion)
        {
            ProducerPlatformVersion = manifest.ProducerPlatformVersion,
            PlatformCeiling = manifest.PlatformCeiling,
        };

    /// <summary>The running process's surface, read on the first assembly that owes a measurement.</summary>
    private static Lazy<ModulePlatformSurface> RunningSurface() =>
        new(() => ModulePlatformSurface.OfRunningProcess(AppContext.BaseDirectory),
            LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// Records a miss and reports it as the zero every caller already handles — or, on a mesh that
    /// opted into <see cref="PrebuiltAssemblySeeder.RequirePrebuiltConfigKey"/>, FAILS with the
    /// named <see cref="PrebuiltRequiredException"/> instead: such a mesh does not compile, so a
    /// miss is not a slow success, it is the distribution lane being dark, and it must fail the
    /// install EARLY, naming what is missing and what fixes it (#2193 §A).
    ///
    /// <para>On the default path the integer return is deliberately unchanged: adoption must never
    /// fail an install there, and widening the contract would ripple through five call sites for
    /// no gain. What changed first (#1782) is that the zero is no longer the ONLY thing that
    /// happened — the reason is named in the log and counted in the ledger; the ledger records the
    /// miss in BOTH modes, so the flag never trades observability for strictness.</para>
    /// </summary>
    private IObservable<int> Miss(string pluginId, BundleAdoptionKind kind, string? reason)
    {
        _ledger?.Record(new BundleAdoptionOutcome(pluginId, kind, _registryUrl, Reason: reason));
        if (_requirePrebuilt)
            return Observable.Throw<int>(new PrebuiltRequiredException(RequiredMessage(
                pluginId, kind.ToString(), reason)));
        return Observable.Return(0);
    }

    /// <summary>
    /// Records an attempt that had nothing to adopt and was RIGHT to have nothing — a module-only
    /// or content-only package (#3768).
    ///
    /// <para>🚨 Unlike <see cref="Miss"/> this never throws on a require-prebuilt mesh, and the
    /// difference is the point rather than an omission. <c>Modules:RequirePrebuilt</c> forbids a
    /// SILENT FALLBACK TO COMPILING; a package that declares no NodeTypes compiles nothing here, so
    /// there is no fallback to forbid. Routing it through <see cref="Miss"/> made such a mesh throw
    /// <see cref="PrebuiltRequiredException"/> for a package that was delivered exactly as
    /// published — failing the install of a correct package on a correctness flag.</para>
    /// </summary>
    private IObservable<int> Nothing(string pluginId, string? reason)
    {
        _ledger?.Record(new BundleAdoptionOutcome(
            pluginId, BundleAdoptionKind.NothingToAdopt, _registryUrl, Reason: reason));
        return Observable.Return(0);
    }

    /// <summary>
    /// The registry advertises no bundle for <paramref name="pluginId"/>. A miss — unless the package
    /// as installed here ships no NodeType and no module: no bake ever seals such a package and nothing
    /// is compiled in its place, so there is nothing the registry failed to serve. Counted as a miss, it
    /// held <c>bundle_adoption</c> at Degraded for good.
    /// </summary>
    private IObservable<int> NotAdvertised(string pluginId, BundleIndex index) =>
        InstalledWithoutAssemblies(pluginId).SelectMany(nothingToAdopt =>
        {
            if (nothingToAdopt)
            {
                _logger?.LogInformation(
                    "Bundle for {Plugin}: {Registry} does not advertise it, and the installed package "
                    + "ships no NodeType and no module — nothing to adopt, and nothing is compiled here "
                    + "in its place", pluginId, _registryUrl);
                return Nothing(pluginId, "the installed package ships no NodeTypes and no module");
            }

            // 🚨 THE MISS THAT WAS COMPLETELY SILENT (#1782 gap 4). This branch returned 0
            // with no log line at all, so "the registry does not advertise this package for
            // my lane" was indistinguishable from a healthy adoption — and the compile that
            // followed looked like normal behaviour rather than the distribution lane being
            // dark. It is exactly the shape of the 2026-08-20 outage, seen from the
            // consumer: an empty index, every consumer quietly compiling, nothing in any
            // log worth reading.
            _logger?.LogWarning(
                "Bundle for {Plugin}: {Registry} does not advertise it on framework "
                + "{Identity}/{Architecture} — {Consequence}. Either that "
                + "registry has no install record and no published module for it, or its "
                + "index is filtered by this instance's grant. {Advertised} package(s) are "
                + "advertised to this instance.",
                pluginId, _registryUrl, PrebuiltAssemblySeeder.LiveFrameworkMvid,
                ReleaseArchitecture.Live, MissConsequence("it will be COMPILED here"),
                index.Bundles?.Count ?? 0);
            return Miss(pluginId, BundleAdoptionKind.NotAdvertised,
                $"{_registryUrl} advertises {index.Bundles?.Count ?? 0} package(s) to this "
                + "instance, and this is not one of them");
        });

    /// <summary>
    /// Whether the install record and the installed nodes BOTH say this package has nothing to compile:
    /// the record lists files, none of them C# source, and names no module; and its partition holds no
    /// NodeType. Anything unread — no record, no file list, a partial or late listing — answers false,
    /// so an unanswered question stays a miss. Read as System: the caller is a boot or install pass.
    /// </summary>
    private IObservable<bool> InstalledWithoutAssemblies(string pluginId)
    {
        var mesh = _hub.ServiceProvider.GetService<IMeshService>();
        if (mesh is null || !IsPlainName(pluginId))
            return Observable.Return(false);

        IObservable<IReadOnlyList<MeshNode>?> Listing(string query) => _hub.ServiceProvider.GetService<AccessService>()
            .RunAsSystem(() => mesh.Query<MeshNode>(MeshQueryRequest.FromQuery(query))
                .Where(change => change.ChangeType == QueryChangeType.Initial)
                .Take(1)
                .Select(change => change.SnapshotIncomplete || change.SilentProviders is { Count: > 0 }
                    ? null
                    : change.Items));

        return Listing($"path:{PackageInstaller.InstalledPartition}/{pluginId} nodeType:{PackageInstaller.PackageNodeType}")
            .Select(nodes => nodes?
                .Select(node => node.ContentAs<PackageManifest>(_hub.JsonSerializerOptions))
                .OfType<PackageManifest>()
                .FirstOrDefault(m => string.Equals(m.Id, pluginId, StringComparison.OrdinalIgnoreCase)))
            .SelectMany(record =>
            {
                if (record is not { InstalledFiles: { Count: > 0 } files }
                    || !string.IsNullOrWhiteSpace(record.Module)
                    || files.Keys.Any(file => file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
                    return Observable.Return(false);

                var roots = InstalledRootsOf(record, files.Keys);
                return roots.Count == 0 || !roots.All(IsPlainName)
                    ? Observable.Return(false)
                    : roots.ToObservable()
                        .SelectMany(root => Listing($"path:{root} scope:subtree nodeType:{MeshNode.NodeTypePath}")
                            .DefaultIfEmpty(null))
                        .All(types => types is { Count: 0 });
            })
            .DefaultIfEmpty(false)
            .Timeout(InstalledReadBudget)
            .Catch((Exception ex) =>
            {
                _logger?.LogWarning(ex,
                    "Bundle for {Plugin}: what the installed package ships could not be read — the missing "
                    + "bundle is counted as a miss", pluginId);
                return Observable.Return(false);
            });
    }

    /// <summary>
    /// The partitions the installed files were WRITTEN to, by the installer's own mapping. Not the
    /// record's id or target: a node-repo package keeps the paths of its files, so a manifest whose id
    /// differs from its folder, if only in case, names a partition that holds nothing.
    /// </summary>
    private ImmutableHashSet<string> InstalledRootsOf(PackageManifest record, IEnumerable<string> files)
    {
        var parsers = new FileFormatParserRegistry(
            _hub.JsonSerializerOptions, _hub.ServiceProvider.GetServices<IFileFormatParser>());
        return files
            .Select(file => PackageInstaller.InstalledNodePathOf(record, file, parsers))
            .OfType<string>()
            .Select(path => path.Split('/')[0])
            .ToImmutableHashSet(StringComparer.Ordinal);
    }

    /// <summary>Whether a name can stand in a query term without changing what the query selects.</summary>
    private static bool IsPlainName(string name) =>
        name.Length > 0 && name.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_');

    /// <summary>How long the two reads of <see cref="InstalledWithoutAssemblies"/> may take together.</summary>
    private static readonly TimeSpan InstalledReadBudget = TimeSpan.FromSeconds(15);

    /// <summary>The consequence half of a miss LOG LINE, truthful per mode: a default mesh
    /// compiles, a require-prebuilt mesh fails the adoption right after the line (#2198 review).</summary>
    private string MissConsequence(string defaultConsequence) =>
        _requirePrebuilt
            ? "the adoption FAILS here (" + PrebuiltAssemblySeeder.RequirePrebuiltConfigKey + ")"
            : defaultConsequence;

    /// <summary>The one message shape for every <see cref="PrebuiltAssemblySeeder.RequirePrebuiltConfigKey"/>
    /// refusal on this lane — package, registry, identity/architecture, miss kind, fix. Pure.</summary>
    private string RequiredMessage(string pluginId, string kind, string? reason) =>
        $"{PrebuiltAssemblySeeder.RequirePrebuiltConfigKey}: no prebuilt assemblies for "
        + $"'{pluginId}' from {_registryUrl} on framework "
        + $"{PrebuiltAssemblySeeder.LiveFrameworkMvid}/{ReleaseArchitecture.Live} "
        + $"({kind}{(string.IsNullOrWhiteSpace(reason) ? "" : $": {reason}")}). "
        + "This mesh does not compile module content — publish or rebake the bundle for this "
        + "framework identity and architecture, then retry the install (MeshWeaver#2193 §A).";

    /// <summary>
    /// Fetches <paramref name="pluginId"/>'s bundle and LANDS the compiled module it carries into
    /// this deployment's <c>modules/</c> tree (#1664 Slice C) — the module counterpart of
    /// <see cref="Adopt"/>, riding the same index, the same download route and the same MVID gate.
    ///
    /// <para>The whole decision is <see cref="ModuleUpdateDecision.Decide"/>, taken BEFORE any
    /// download: an up-to-date module, an uninstalled module and a policy-declined unattended run
    /// each cost zero bytes. 🚨 There is NO platform gate on this side since #3648: the bundle's
    /// declared <c>minMeshVersion</c> floor (<see cref="ModulePlatformFloor"/>) is ADVISORY — worded
    /// into the log line, never a skip — and MVID equality never was one (that strict gate is the
    /// NodeType lane's, <see cref="Adopt"/>). Whether the bytes can load here is MEASURED by
    /// <see cref="ModuleLandingService"/>'s link probe at placement, which is the one refusal on
    /// this path; a module built against a different platform build lands fine as long as it
    /// links. Landing is restart-as-activation — the sidecar's <c>PendingRestart</c> is the
    /// step-10 signal; the module LOADS at the next restart.</para>
    ///
    /// <para>Emits how many module files were landed — zero is a normal, non-error outcome (nothing
    /// to land, or the bytes do not link against this platform). Like <see cref="Adopt"/>, nothing
    /// here may fail an install: every refusal is logged and absorbed. Cold: nothing is fetched
    /// until Subscribe.</para>
    /// </summary>
    /// <param name="pluginId">The package id whose bundle carries the module.</param>
    /// <param name="moduleName">The module's entry-assembly name (the package manifest's
    /// <see cref="PackageManifest.Module"/> declaration).</param>
    /// <param name="packagePath">The install record's mesh path, recorded on the activation entry.</param>
    /// <param name="unattended">True on the reconciler's background lane. An explicit install
    /// passes false: the operator asked, and the module is part of what they asked for.</param>
    /// <param name="policyDecline">On the unattended lane, why THIS package's own update policy
    /// declines an unattended landing (<see cref="PackageUpdatePolicy.Notify"/> / <c>None</c> on
    /// its install record — <see cref="PackageManifest.EffectiveUpdatePolicy"/>), or null when it
    /// is <see cref="PackageUpdatePolicy.Auto"/>. Per package, never the platform's image policy:
    /// the two are separate since 2026-09-14. Ignored when <paramref name="unattended"/> is false.</param>
    public IObservable<int> AdoptModule(
        string pluginId, string moduleName, string? packagePath = null, bool unattended = false,
        string? policyDecline = null) =>
        AdoptModuleOutcome(pluginId, moduleName, packagePath, unattended, policyDecline)
            .Select(outcome => outcome.FilesLanded);

    /// <summary>
    /// <see cref="AdoptModule"/> with its WHOLE answer rather than a file count — what the registry
    /// served (version and declared floor), what was landed before, the decision's own sentence,
    /// how many files landed and, when nothing landed although the decision said land, the named
    /// refusal. The module reload (<c>Doc/Architecture/ModuleReload</c>) reports every one of these
    /// on its request node; the count-only form stays for every caller that needs no more. ONE
    /// implementation: <see cref="AdoptModule"/> is this, projected. Never faults — every failure
    /// is absorbed into <see cref="ModuleAdoptOutcome.Failure"/>, exactly as the count form absorbs
    /// it into zero.
    /// </summary>
    /// <param name="pluginId">The package id whose bundle carries the module.</param>
    /// <param name="moduleName">The module's entry-assembly name.</param>
    /// <param name="packagePath">The install record's mesh path, recorded on the activation entry.</param>
    /// <param name="unattended">True on the reconciler's background lane; false for an explicit request.</param>
    /// <param name="policyDecline">On the unattended lane, why the package's own policy declines.</param>
    public IObservable<ModuleAdoptOutcome> AdoptModuleOutcome(
        string pluginId, string moduleName, string? packagePath = null, bool unattended = false,
        string? policyDecline = null) =>
        AdoptModuleOutcomeAs(pluginId, moduleName, packagePath, unattended, policyDecline, intent: null);

    /// <summary>
    /// <see cref="AdoptModuleOutcome"/> naming the <see cref="PackageRecordWriteIntent"/> its landing
    /// is stated under at the install record's owner (<see cref="ModuleLandingOwner"/>): a person's
    /// catalog install (<see cref="PackageRecordWriteIntent.Person"/>) lands while a retirement has not
    /// started removing the record and clears it; every other intent — null included — is refused
    /// while the package is being retired. A distinct NAME, not an overload (CS0419 in dependents).
    /// </summary>
    internal IObservable<ModuleAdoptOutcome> AdoptModuleOutcomeAs(
        string pluginId, string moduleName, string? packagePath, bool unattended,
        string? policyDecline, string? intent)
    {
        var landing = _hub.ServiceProvider.GetService<ModuleLandingService>();
        if (landing is null)
        {
            _logger?.LogWarning(
                "Module bundle for {Plugin}: no ModuleLandingService on this host — nothing landed",
                pluginId);
            return Observable.Return(new ModuleAdoptOutcome
            {
                Registry = _registryUrl,
                Failure = "this host registers no module landing service — nothing can land here",
            });
        }

        // 🚨 Whether the install record exists is read FIRST — before the plan's index and activation
        // reads (#7974 review, round 2): the whole adoption, plan included, is the window an
        // uninstall can remove the record in, and a landing that belonged to a record must know it.
        // 🚨 No path named ⇒ the CANONICAL install record (#7974 review, round 3): an adoption of
        // package X belongs to Plugins/X whether or not its caller spelled it out, so a landing never
        // skips that record's owner — its retirement and its operation queue — by omission.
        packagePath = string.IsNullOrWhiteSpace(packagePath)
            ? $"{PackageInstaller.InstalledPartition}/{pluginId}"
            : packagePath;
        return RecordAtPlan(packagePath)
            .SelectMany(atPlan => PlanModuleAdoption(pluginId, moduleName, unattended, policyDecline, landing, intent)
                .SelectMany(plan => ExecuteModuleAdoption(plan, pluginId, moduleName, packagePath, intent,
                    atPlan.Exists, atPlan.Incarnation)))
            .Catch((Exception ex) =>
            {
                // A distribution hiccup must not fail the install/reconcile that asked — the module
                // simply stays as it is until the next boot or a manual re-install.
                // The cause rides IN the message: the attached exception lives on separate log
                // lines that single-line pipelines (Loki greps) never pair with this one, and
                // "landing failed" with no reason made a stuck production module a night-long
                // dig (Plugins#959).
                _logger?.LogWarning(ex,
                    "Module '{Module}' of {Plugin}: landing failed — the module is unchanged. "
                    + "Cause: {Cause}",
                    moduleName, pluginId, ex.Message);
                return Observable.Return(LandingFaultOutcome(_registryUrl, ex));
            });
    }

    /// <summary>
    /// What an adoption WOULD do, decided without downloading a byte (the half of
    /// <see cref="AdoptModuleOutcome"/> before any transfer): the shared index read, the activation
    /// read and <see cref="ModuleUpdateDecision"/>. A caller that must guard a LANDING — and only a
    /// landing — reads <see cref="ModuleAdoptionPlan.Lands"/> and then calls
    /// <see cref="ExecuteModuleAdoption"/> on the same plan, so the bundle it guarded is the bundle
    /// that lands (MeshWeaver#6192, review on #7736). Faults propagate; the caller's catch decides.
    /// </summary>
    /// <param name="pluginId">The package id.</param>
    /// <param name="moduleName">The module's entry-assembly name.</param>
    /// <param name="unattended">True on the reconciler's background lane.</param>
    /// <param name="policyDecline">On the unattended lane, why the package's own policy declines.</param>
    /// <param name="landing">The landing service.</param>
    /// <param name="intent">The <see cref="PackageRecordWriteIntent"/> of the install asking. A
    /// PERSON's install (<see cref="PackageRecordWriteIntent.Person"/>) re-installs a module an
    /// uninstall disabled — the decision reads the disabled entry as "never landed here" — and the
    /// install record's owner still decides whether that landing is carried out
    /// (<see cref="ModuleLandingOwner"/>). Every other lane keeps <see cref="ModuleUpdateAction.SkipUninstalled"/>.</param>
    internal IObservable<ModuleAdoptionPlan> PlanModuleAdoption(
        string pluginId, string moduleName, bool unattended, string? policyDecline, ModuleLandingService landing,
        string? intent = null)
    {
        var declineOnLane = Observable.Return<string?>(unattended ? policyDecline : null);
        return SharedIndex()
            .Take(1)
            .SelectMany(index => landing.GetActivation().Take(1)
                .SelectMany(activation => declineOnLane
                    .Select(declined =>
                    {
                        var bundle = index.Bundles?.FirstOrDefault(b =>
                            string.Equals(b.Plugin, pluginId, StringComparison.OrdinalIgnoreCase)
                            && !string.IsNullOrWhiteSpace(b.Module));
                        var entry = activation.Entries.FirstOrDefault(e =>
                            string.Equals(e.Name, moduleName, StringComparison.OrdinalIgnoreCase));
                        // 🚨 A person installing the package again lifts its uninstall (#7974 review,
                        // round 2): "an unattended update must not re-install it" is the rule
                        // SkipUninstalled states, and a person's catalog install is not one. The
                        // disabled entry reads as never landed; floors, policy and the owner's own
                        // authorization at execution all still apply.
                        if (intent == PackageRecordWriteIntent.Person && entry is { Enabled: false })
                            entry = null;

                        // 🚨 #2417 — the presence probe, bound to the landing service's OWN base
                        // directory and resolved by ModuleActivationBoot, which is the same rule
                        // boot uses. Never MeshBuilder.ResolveModulePath: its app-closure fallback
                        // would find a same-named platform DLL and report a landed module that was
                        // never landed here.
                        var verdict = ModuleUpdateDecision.Decide(
                            bundle?.Version, bundle?.MinMeshVersion,
                            ModulePlatformFloor.DeclineReason, entry, declined,
                            e => ModuleActivationBoot.LandedModuleDllExists(landing.BaseDirectory, e),
                            // 🚨 Plugins#931: the version alone answered "already landed" for an
                            // artifact this deployment does not hold — a module rebuilt against a
                            // new platform republishes under the SAME version. The identity the
                            // registry advertises for these module bytes is the other half of
                            // "already landed", and it is the value LandFromBundle records below,
                            // so the two sides converge after one landing.
                            bundle?.FrameworkMvid,
                            // 🚨 policy package-min-mesh-version: a bundle whose declared floor is
                            // above the running platform is held — the landed generation keeps
                            // running and the bundle lands once the platform rolls to it.
                            floorHold: PackagePlatformFloorGate.HoldFor(_hub));

                        // 🚨 The registry serves this package only as another line's build
                        // (MeshWeaver.Plugins#5550): say THAT, never "lists no bundle" — the landing
                        // log and the reload request node must name the line as the reason.
                        if (bundle is null
                            && BundleLine.OnlyForeign(index.ForeignLine, pluginId, _runningLine) is { } foreignOnly)
                            verdict = new ModuleUpdateVerdict(ModuleUpdateAction.SkipNoBundle, foreignOnly);

                        var decided = new ModuleAdoptOutcome
                        {
                            Registry = _registryUrl,
                            Verdict = verdict,
                            ServedVersion = bundle?.Version,
                            ServedFloor = bundle?.MinMeshVersion,
                            LandedBefore = entry?.Version,
                        };
                        if (verdict.Action != ModuleUpdateAction.Land)
                        {
                            // SkipUpToDate is the steady state — one line per module per bundle
                            // pass, every pass (measured 2026-10-26: ~180 lines/h on the build
                            // instance, 7-10 per module per hour on every namespace). It is Debug;
                            // every OTHER non-landing verdict (a floor hold, a framework decline)
                            // is a decision an operator reads and stays Information.
                            _logger?.Log(
                                verdict.Action == ModuleUpdateAction.SkipUpToDate ? LogLevel.Debug : LogLevel.Information,
                                "Module '{Module}' of {Plugin}: {Action} — {Reason}",
                                moduleName, pluginId, verdict.Action, verdict.Reason);
                            return new ModuleAdoptionPlan(decided, null, index);
                        }

                        return new ModuleAdoptionPlan(decided, bundle, index);
                    })));
    }

    /// <summary>
    /// Carries out a <see cref="PlanModuleAdoption"/> plan: a plan that does not land is answered
    /// as decided, with nothing fetched; a landing plan downloads exactly the planned bundle and
    /// lands it. Faults propagate; <see cref="AdoptModuleOutcome"/> catches them.
    /// </summary>
    /// <param name="plan">The plan.</param>
    /// <param name="pluginId">The package id.</param>
    /// <param name="moduleName">The module's entry-assembly name.</param>
    /// <param name="packagePath">The install record's mesh path, recorded on the activation entry.</param>
    /// <param name="intent">The <see cref="PackageRecordWriteIntent"/> the landing is stated under at
    /// the install record's owner; null for every lane that is not a person's install.</param>
    /// <param name="recordAtPlan">Whether the install record existed when the adoption BEGAN —
    /// read before the plan (<see cref="RecordAtPlan"/>); null reads it here, before the download.</param>
    /// <param name="incarnationAtPlan">That record's <see cref="PackageManifest.Incarnation"/>, read with
    /// <paramref name="recordAtPlan"/>; ignored when <paramref name="recordAtPlan"/> is null.</param>
    internal IObservable<ModuleAdoptOutcome> ExecuteModuleAdoption(
        ModuleAdoptionPlan plan, string pluginId, string moduleName, string? packagePath, string? intent = null,
        bool? recordAtPlan = null, string? incarnationAtPlan = null)
    {
        if (!plan.Lands)
            return Observable.Return(plan.Decided);
        var decided = plan.Decided;
        var bundle = plan.Bundle;
        var index = plan.Index;
        _logger?.LogInformation(
            "Module '{Module}' of {Plugin}: {Reason}",
            moduleName, pluginId, decided.Verdict?.Reason);
        var advertised = bundle!;
        // 🚨 Whether the install record existed when the adoption began (#7974 review): a landing
        // that belonged to a record and finds it gone when the bytes arrive has lost its owner to an
        // uninstall, and is refused (ModuleLandingOwner.Land) — only a landing that never had a record
        // is a fresh package's. Callers read it BEFORE planning; null reads it here.
        var atStart = recordAtPlan is { } known
            ? Observable.Return((Exists: known, Incarnation: incarnationAtPlan))
            : RecordAtPlan(packagePath);
        return atStart.SelectMany(hadRecord => Download(pluginId, advertised, index)
            .SelectMany(result => result.Bytes is null
                ? Miss(pluginId, result.Kind, result.Reason)
                    .Select(_ => decided with
                    {
                        Failure = $"the bundle {advertised.Version} could not be fetched ({result.Kind})"
                                  + (string.IsNullOrWhiteSpace(result.Reason) ? "" : $": {result.Reason}"),
                        // A 503/429/timeout is a fault that clears on its own (Faulted,
                        // retried); a 404/403 or a refused artifact is decided (Failed).
                        Transient = result.Transient,
                    })
                : LandFromBundleOutcome(
                        pluginId, moduleName, packagePath, advertised.Version, result.Bytes,
                        advertised.FrameworkMvid, intent, hadRecord.Exists, hadRecord.Incarnation)
                    .Select(landed => decided with
                    {
                        FilesLanded = landed.Count,
                        LandedVersion = landed.Count > 0 ? landed.Version : null,
                        Failure = landed.Refusal,
                        // 🚨 An owner's answer that is a transient FAULT (an I/O error landing the
                        // staged bytes) stays retryable — Faulted, re-armed — never a terminal Failed
                        // (#7974 review, round 5). Decided refusals carry false.
                        Transient = landed.Refusal is not null && landed.Transient,
                    })));
    }

    /// <summary>Whether an install record exists at <paramref name="packagePath"/> — read from
    /// storage, false when no path is named. What an adoption reads at its START, so its landing knows
    /// whether it belonged to a record (<see cref="ModuleLandingOwner"/>). Cold.</summary>
    /// <param name="packagePath">The install record's path, or null.</param>
    internal IObservable<bool> RecordExists(string? packagePath)
    {
        var storage = _hub.ServiceProvider.GetService<IStorageAdapter>();
        return string.IsNullOrWhiteSpace(packagePath) || storage is null
            ? Observable.Return(false)
            : storage.Read(packagePath, _hub.JsonSerializerOptions).Take(1).DefaultIfEmpty(null).Select(n => n is not null);
    }

    /// <summary>Whether an install record exists at <paramref name="packagePath"/> and WHICH install it
    /// is (<see cref="PackageManifest.Incarnation"/>) — read from storage when an adoption BEGINS, so its
    /// landing is refused by a record that was replaced while the bytes travelled (#7974 review). Cold.</summary>
    /// <param name="packagePath">The install record's path, or null.</param>
    internal IObservable<(bool Exists, string? Incarnation)> RecordAtPlan(string? packagePath)
    {
        var storage = _hub.ServiceProvider.GetService<IStorageAdapter>();
        return string.IsNullOrWhiteSpace(packagePath) || storage is null
            ? Observable.Return((Exists: false, Incarnation: (string?)null))
            : storage.Read(packagePath, _hub.JsonSerializerOptions).Take(1).DefaultIfEmpty(null)
                .Select(n => (Exists: n is not null, Incarnation: n?.ContentAs<PackageManifest>(_hub.JsonSerializerOptions)?.Incarnation));
    }

    /// <summary>A planned adoption: what was decided, and — when it lands — the exact bundle and the
    /// index snapshot it was read from.</summary>
    /// <param name="Decided">The outcome as decided (no transfer yet).</param>
    /// <param name="Bundle">The bundle a landing plan downloads; null when the plan does not land.</param>
    /// <param name="Index">The index snapshot the plan was read from.</param>
    internal sealed record ModuleAdoptionPlan(ModuleAdoptOutcome Decided, BundleRef? Bundle, BundleIndex Index)
    {
        /// <summary>Whether this plan LANDS a bundle (the only plan that transfers anything).</summary>
        public bool Lands => Bundle is not null;
    }

    /// <summary>
    /// The outcome of an HTTP-route adoption that FAULTED (anything thrown on the way — the feed
    /// read, the download, the landing). Whether it is retried is the shared classifier's call
    /// (<see cref="TransientRegistryFailure"/>): a registry refusal (a
    /// <see cref="RegistryRefusedException"/>, a 404/403 answer, a digest mismatch) is decided —
    /// <c>Failed</c>, never re-armed — and everything else (a 503/429, a timeout, a reset, an
    /// unexpected crash) is <c>Faulted</c> and retried. This route used to mark every fault
    /// transient by itself, so a deliberate refusal on it was retried forever (MeshWeaver#6172).
    /// </summary>
    internal static ModuleAdoptOutcome LandingFaultOutcome(string? registryUrl, Exception fault) => new()
    {
        Registry = registryUrl,
        Failure = $"landing failed — the module is unchanged: {fault.Message}",
        Transient = TransientRegistryFailure.IsTransient(fault),
    };

    /// <summary>
    /// Reads the downloaded bundle's module section and lands it. The declared platform FLOOR in
    /// the archive's manifest is LOGGED here (Information) when it ranks above the running platform
    /// — "declares platform ≥ X; running Y" — and the landing proceeds: since #3648 the floor is
    /// advisory, and the one gate is <see cref="ModuleLandingService"/>'s measured link probe at
    /// placement. (This used to be a second refusal, "DECLINED … nothing landed", on the same
    /// string comparison that held every production portal on 2026-09-07.) The name-drift refusal
    /// stays: a bundle declaring a different module than the package is never landed. The MVID
    /// the bundle records is logged as DIAGNOSTIC metadata, never refused.
    /// </summary>
    /// <param name="advertisedFrameworkMvid">
    /// 🚨 The framework identity the registry advertised for THESE module bytes
    /// (<see cref="BundleRef.FrameworkMvid"/>) — recorded on the activation entry in preference to
    /// the archive's manifest-level value, and the reason the update decision converges
    /// (Plugins#931).
    ///
    /// <para>The manifest-level <c>frameworkMvid</c> is the identity the CONSUMER REQUESTED on the
    /// download URL — the registry stamps the served bundle with the lane it resolved NodeType
    /// assemblies for. For a module that is the wrong claim: the bytes come off the registry's
    /// shelf exactly as their producer's CI packed them, whatever lane asked. Recording the
    /// requested identity is what made the comparison in <see cref="ModuleUpdateDecision"/>
    /// impossible to converge — every reconcile would re-land, because the entry could never come
    /// to agree with what the index advertises.</para>
    ///
    /// <para>Null falls back to the manifest's value, which is the pre-#931 behaviour and what an
    /// older registry's index leaves us with.</para>
    /// </param>
    // Internal for the ModuleFunnelTest pin (InternalsVisibleTo): the land half without HTTP.
    internal IObservable<int> LandFromBundle(
        string pluginId, string moduleName, string? packagePath, string version, byte[] bundleBytes,
        string? advertisedFrameworkMvid = null) =>
        LandFromBundleOutcome(pluginId, moduleName, packagePath, version, SpooledBundle.Of(bundleBytes), advertisedFrameworkMvid)
            .Select(landed => landed.Count);

    /// <summary>
    /// <see cref="LandFromBundle"/> with the refusal it absorbed NAMED: the count landed, the
    /// version the bundle declares for its module bytes, and — when nothing landed — why (a version
    /// mislabel, a module-name drift, an empty payload). A landing-service refusal (the link probe)
    /// still faults, exactly as before, and the caller's catch names it.
    /// </summary>
    internal IObservable<(int Count, string? Version, string? Refusal, bool Transient)> LandFromBundleOutcome(
        string pluginId, string moduleName, string? packagePath, string version, SpooledBundle archive,
        string? advertisedFrameworkMvid = null, string? intent = null, bool recordAtPlan = false,
        string? incarnationAtPlan = null) =>
        // The archive and the bundle read from it stay open until the landing has ANSWERED: the entries are
        // opened one at a time wherever they are written (staged for the owner, or landed here).
        archive.Reading(spooled =>
        // Not atomic: opening verifies one entry at a time, and the token is checked between them.
        _httpPool.InvokeBlocking(ct => ModuleBundle.Open(spooled.FromStart(), ct))
            .SelectMany(opened => Observable.Using(() => opened, bundle =>
            {
                var manifest = bundle.Manifest;
                var files = bundle.Files;
                // Exactly the condition under which SeedAll would answer "declares no NodeTypes":
                // a manifest this lane does not decline, no stated miss, no NodeType assembly.
                if (PrebuiltAssemblySeeder.DeclineReason(manifest?.FrameworkMvid) is null
                    && BundleReader.DeclaresNothingToAdopt(manifest))
                    _offerings?.Remember(_registryUrl, pluginId, version, advertisedFrameworkMvid, BundleOffering.OfferingOf(manifest));

                // 🚨 #3648 — ADVISORY, not a refusal. "Module bundle for {Plugin} DECLINED:
                // {Reason} — nothing landed" stood here and returned 0; on 2026-09-07 it declined
                // every rc-floored bundle on every ci-built portal. The link probe at placement
                // decides whether these bytes load; this line only says what they claim.
                if (ModulePlatformFloor.DeclineReason(manifest?.Module?.MinMeshVersion) is { } advisory)
                    _logger?.LogInformation(
                        "Module bundle for {Plugin} declares platform ≥ {Floor}; this deployment "
                        + "runs {Running} — advisory, the link probe decides at placement: {Advisory}",
                        pluginId, manifest?.Module?.MinMeshVersion,
                        ModulePlatformFloor.RunningVersion ?? "(unknown)", advisory);

                if (files.Count == 0)
                {
                    _logger?.LogInformation(
                        "Module bundle for {Plugin} carries no (complete) module payload — nothing landed",
                        pluginId);
                    return Observable.Return<(int, string?, string?, bool)>(
                        (0, null, "the bundle carries no (complete) module payload — nothing landed", false));
                }

                // 🚨 MeshWeaver#6067 — the generation is stamped with the version the BUNDLE
                // declares for these module bytes, never with the version it was ADVERTISED at, and
                // the two must agree. A registry once served the 1.19.4 bytes under an index entry
                // reading 1.20.1; every consumer landed them stamped "1.20.1", a dependent requiring
                // AI@^1.20.0 passed every check and threw MissingMethodException at run time, and
                // the mislabelled entry then read as "already landed" to the update decision, so
                // the real 1.20.1 could not displace it. Refused, loudly, naming both.
                if (VersionMislabel(version, manifest) is { } mislabel)
                {
                    _logger?.LogError(
                        "Module bundle for {Plugin} REFUSED — nothing landed: {Mislabel}",
                        pluginId, mislabel);
                    return Observable.Return<(int, string?, string?, bool)>((0, null, $"the bundle was refused — {mislabel}", false));
                }
                var declaredVersion = DeclaredModuleVersion(manifest) ?? version;

                // The bundle must be the module the PACKAGE declared — a producer/catalog drift
                // here would land bytes under an identity the boot union never asks for.
                if (manifest?.Module?.AssemblyName is { Length: > 0 } declared
                    && !string.Equals(declared, moduleName, StringComparison.OrdinalIgnoreCase))
                {
                    _logger?.LogWarning(
                        "Module bundle for {Plugin} declares module '{Declared}' but the package "
                        + "declares '{Expected}' — nothing landed", pluginId, declared, moduleName);
                    return Observable.Return<(int, string?, string?, bool)>((0, null,
                        $"the bundle declares module '{declared}' but the package declares '{moduleName}' — nothing landed", false));
                }

                var landing = _hub.ServiceProvider.GetRequiredService<ModuleLandingService>();
                // 🚨 Through the install record's OWNER (MeshWeaver.Plugins#5055, ModuleLandingOwner):
                // the download above may have outlived an uninstall that started after it was planned,
                // so the landing is DECIDED where it executes — by the record's own hub, one module
                // operation at a time, against the retirement as it stands then; or, for a fresh
                // package with no record, against the module's own tombstone on the volume.
                return ModuleLandingOwner.Land(_hub, landing, new ModuleLandingArguments(
                        moduleName, files)
                    {
                        // Which exact platform build produced these bytes — the registry's
                        // per-bundle claim first, the archive's requested-lane stamp only as the
                        // legacy fallback. Still never a LANDING gate (the link probe is), but no
                        // longer merely diagnostic: ModuleUpdateDecision reads it back to tell a
                        // rebuild from a no-op (Plugins#931).
                        FrameworkMvid = advertisedFrameworkMvid ?? manifest!.FrameworkMvid,
                        PackagePath = packagePath,
                        Version = declaredVersion,
                        MinMeshVersion = manifest!.Module?.MinMeshVersion,
                        // A view pack's wwwroot rides the bundle (#1724's provider serves it from
                        // the module folder); without this the pack lands unstyled and its
                        // collocated JS 404s.
                        StaticAssets = bundle.StaticAssets,
                        // #4158 — the producing repository's commit these bytes were built from,
                        // read off the bundle the consumer actually downloaded. Recorded on the
                        // activation entry so this deployment's [ModuleLoad] line can say what the
                        // loaded generation came FROM, not only what its file looks like. Absent on
                        // a bundle whose producer recorded none, which prints "(unrecorded)".
                        SourceCommit = manifest!.SourceCommit,
                        // #4126 — the module's RID-specific NATIVE payloads. Same read and same
                        // rule as the assets, for a failure one step harder: without this the
                        // module lands complete in every visible respect, loads, and throws
                        // DllNotFoundException at its first P/Invoke. The layout IS the contract
                        // and is checked on both sides — the reader refuses a bundle declaring
                        // anything but runtimes/<rid>/native/<file>, and the landing refuses it
                        // again before a byte reaches disk.
                        NativeAssets = bundle.NativeAssets,
                    }, intent, recordAtPlan, _logger, incarnationAtPlan)
                    .Select(verdict => verdict.Applied
                        ? (Count: files.Count, Version: (string?)declaredVersion, Refusal: (string?)null, Transient: false)
                        : (Count: 0, Version: (string?)null, Refusal: (string?)verdict.Detail, Transient: verdict.Transient))
                    .Do(landed =>
                    {
                        if (landed.Count > 0)
                            _logger?.LogInformation(
                                "Module '{Module}' of {Plugin} landed ({Count} file(s), version {Version}) "
                                + "— RESTART REQUIRED to load it", moduleName, pluginId, landed.Count, declaredVersion);
                        else
                            _logger?.LogInformation(
                                "Module '{Module}' of {Plugin}: NOT landed — {Refusal}", moduleName, pluginId, landed.Refusal);
                    });
            })));

    /// <summary>
    /// The version a downloaded bundle declares for its MODULE bytes: the module section's own
    /// <see cref="BundleReader.ModuleRef.Version"/> (stated by a registry since MeshWeaver#6067),
    /// else the manifest-level <see cref="BundleReader.Manifest.Version"/> (what every producer
    /// packs), else null. Pure.
    /// </summary>
    /// <param name="manifest">The bundle's manifest, or null.</param>
    internal static string? DeclaredModuleVersion(BundleReader.Manifest? manifest) =>
        manifest?.Module?.Version is { Length: > 0 } moduleVersion && !string.IsNullOrWhiteSpace(moduleVersion)
            ? moduleVersion.Trim()
            : manifest?.Version is { Length: > 0 } version && !string.IsNullOrWhiteSpace(version)
                ? version.Trim()
                : null;

    /// <summary>
    /// 🚨 Why a bundle's module bytes must NOT be landed under <paramref name="advertisedVersion"/>
    /// (MeshWeaver#6067), or null when they may: the bundle declares a version for them
    /// (<see cref="DeclaredModuleVersion"/>) and it is not the advertised one. Exact TEXT,
    /// case-insensitive — the rule the index and the download route match versions by; a SemVer
    /// comparison reads unparseable parts as 0 and would call two different labels equal. A bundle
    /// that declares nothing cannot disagree, and lands under the advertised version as before.
    /// Pure, so the refusal is pinnable without HTTP.
    /// </summary>
    /// <param name="advertisedVersion">The version the registry's index advertised.</param>
    /// <param name="manifest">The downloaded bundle's manifest.</param>
    internal static string? VersionMislabel(string? advertisedVersion, BundleReader.Manifest? manifest)
    {
        var declared = DeclaredModuleVersion(manifest);
        if (declared is null || string.IsNullOrWhiteSpace(advertisedVersion)
            || string.Equals(declared, advertisedVersion.Trim(), StringComparison.OrdinalIgnoreCase))
            return null;
        return $"the registry advertised version {advertisedVersion.Trim()}, but the bundle's "
               + $"module '{manifest?.Module?.AssemblyName ?? "(unnamed)"}' declares its bytes are "
               + $"version {declared}. Landing them would stamp a generation with a version its "
               + "bytes are not, so every dependency floor and every update decision downstream "
               + "would read a lie. The registry must advertise these bytes at the version they "
               + "were published at, or publish the advertised version's bytes.";
    }

    /// <summary>
    /// Downloads the bundle, or emits null when the registry has none for this plugin/version.
    /// </summary>
    /// <summary>
    /// A fetch's outcome: the bytes, or the NAMED reason there are none. A bare <c>byte[]?</c>
    /// collapsed "404 for this lane" and "the registry is down" into the same null, and the caller
    /// then collapsed that into the same 0 as a successful adoption.
    /// </summary>
    /// <param name="Bytes">The bundle, or null when there is none.</param>
    /// <param name="Kind">Why there are none (or <see cref="BundleAdoptionKind.Adopted"/>).</param>
    /// <param name="Reason">The registry's or the transport's own words.</param>
    /// <param name="Transient">The miss may clear on its own — a 503, 429, timeout or reset
    /// (<see cref="TransientRegistryFailure"/>) — so a reload that met it is <c>Faulted</c> and
    /// retried, never a final <c>Failed</c> (MeshWeaver#6172).</param>
    /// <param name="ETag">The registry's strong tag for <paramref name="Bytes"/> on the HTTP route —
    /// the tag a 304 confirmed, or the one a 200 stated; null for an OCI artifact (its digest is its
    /// identity) and for a registry that states none.</param>
    internal sealed record FetchResult(
        SpooledBundle? Bytes, BundleAdoptionKind Kind, string? Reason = null, bool Transient = false, string? ETag = null);

    /// <summary>
    /// The bytes of <paramref name="bundle"/>: from the fleet's OCI registry by digest when the
    /// index names an <see cref="BundleRef.Artifact"/>, from the registry's HTTP bundle route
    /// otherwise — the pre-artifact path, byte for byte.
    /// </summary>
    private IObservable<FetchResult> Download(string pluginId, BundleRef bundle, BundleIndex index)
    {
        if (bundle.Artifact is not { Length: > 0 } artifact)
            return DownloadOverHttp(pluginId, bundle.Version);
        if (ArtifactKeyTarget(_registryUrl, index.ArtifactRegistry, artifact) is { } refusal)
        {
            // Decided BEFORE any request: the instance key never travels to a host this registry
            // did not declare. The bytes are still the registry's to serve, over its own HTTP route
            // — which is where they came from before artifacts existed — so nothing that adopts
            // today stops adopting.
            _logger?.LogInformation(
                "Bundle for {Plugin}@{Version}: {Refusal} — taking {Registry}'s HTTP bundle route instead",
                pluginId, bundle.Version, refusal, _registryUrl);
            return DownloadOverHttp(pluginId, bundle.Version);
        }
        return DownloadArtifact(pluginId, bundle.Version, artifact);
    }

    /// <summary>
    /// 🚨 ONE TRUST RULE for the instance key (MeshWeaver#4123): the key held for registry mount
    /// <paramref name="registryUrl"/> is presented to an artifact's OCI host only when that host IS
    /// the mount's own host, or the mount's index DECLARES it (<paramref name="declaredArtifactRegistry"/>,
    /// <see cref="BundleIndex.ArtifactRegistry"/>). The declaration is the registry's — the party
    /// whose key it is — never the bundle entry's, which a publisher writes: before this, the
    /// client presented the key to whatever host a catalog entry named. The self-updater already
    /// refused an undeclared validator (#4094); this brings the bundle client to the same rule.
    /// Whole-host, case-insensitive; a reference that does not parse is not a target. Returns null
    /// when the key may go, else the sentence naming why not. Pure.
    /// </summary>
    internal static string? ArtifactKeyTarget(string registryUrl, string? declaredArtifactRegistry, string artifact)
    {
        if (!OciReference.TryParse(artifact, out var reference) || reference is null)
            return $"the advertised artifact '{artifact}' is not an OCI reference";
        var host = BareHost(reference.Registry);
        var own = Uri.TryCreate(registryUrl, UriKind.Absolute, out var mount) ? mount.Authority : null;
        if (host.Length > 0 && string.Equals(host, own, StringComparison.OrdinalIgnoreCase))
            return null;
        var declared = BareHost(declaredArtifactRegistry);
        if (host.Length > 0 && declared.Length > 0 && string.Equals(host, declared, StringComparison.OrdinalIgnoreCase))
            return null;
        return declared.Length == 0
            ? $"the artifact is on '{host}', which is not {registryUrl}'s own host and that registry declares no artifact registry, so this instance's key is not presented there"
            : $"the artifact is on '{host}', but {registryUrl} declares '{declared}' as its artifact registry, so this instance's key is not presented there";
    }

    /// <summary>A registry host as written in a reference or a declaration — scheme and path dropped, never userinfo-stripped (a host carrying userinfo matches nothing). Pure.</summary>
    private static string BareHost(string? value)
    {
        var v = (value ?? "").Trim();
        var scheme = v.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) v = v[(scheme + 3)..];
        var slash = v.IndexOf('/');
        if (slash >= 0) v = v[..slash];
        return v;
    }

    /// <summary>
    /// The artifact path (<c>Doc/Architecture/PluginBundlesInTheRegistry</c>): the manifest by
    /// digest, then its <see cref="OciRegistryClient.BundleLayerMediaType"/> layer by digest, both
    /// verified by <see cref="OciRegistryClient"/> — so what lands is provably the archive the
    /// publication sealed. The credential is the one this client already holds for the plugin
    /// registry that advertised the artifact; the registry edge validates it at that registry's
    /// token route.
    ///
    /// <para>🚨 There is no HTTP fallback on this path. A digest mismatch is a REFUSAL — the
    /// registry served bytes that are not the artifact, and the only correct outcome is that nothing
    /// lands (<see cref="BundleAdoptionKind.ArtifactRefused"/>). A transport failure is a miss
    /// (<see cref="BundleAdoptionKind.FetchFailed"/>) like any other: logged, counted, and the
    /// consumer compiles or keeps what it has, exactly as for an HTTP failure.</para>
    /// </summary>
    private IObservable<FetchResult> DownloadArtifact(string pluginId, string version, string artifact)
    {
        if (!OciReference.TryParse(artifact, out var reference) || reference!.Digest is null)
        {
            _logger?.LogWarning(
                "Bundle for {Plugin}@{Version}: the index names artifact '{Artifact}', which is not a "
                + "digest-addressed OCI reference (<registry>/<repository>@sha256:…) — {Consequence}",
                pluginId, version, artifact, MissConsequence("will compile"));
            return Observable.Return(new FetchResult(null, BundleAdoptionKind.FetchFailed,
                $"the advertised artifact reference '{artifact}' is not digest-addressed"));
        }

        return Observable.Defer(() =>
        {
            var started = Stopwatch.GetTimestamp();
            var client = new OciRegistryClient(
                _hub, reference.Registry, _credential,
                httpClientName: InstanceRegistrationClient.BundleHttpClientName, logger: _logger);
            return client.GetManifest(reference.Repository, reference.Digest)
                .SelectMany(manifest =>
                {
                    var layer = manifest.Layers.FirstOrDefault(l => string.Equals(
                        l.MediaType, OciRegistryClient.BundleLayerMediaType, StringComparison.OrdinalIgnoreCase));
                    if (layer is null)
                        return Observable.Throw<FetchResult>(new RegistryRefusedException(
                            $"the manifest {reference.Digest} at {reference.Registry}/{reference.Repository} "
                            + $"carries no {OciRegistryClient.BundleLayerMediaType} layer"));
                    // Closed, never landed, when the transfer faults: the archive is handed on only with
                    // the receipt, which the client emits only once the bytes hashed to the layer's digest.
                    var archive = NewArchive();
                    return client.GetBlob(reference.Repository, layer.Digest, archive.Destination)
                        .Select(receipt =>
                        {
                            _logger?.LogInformation(
                                "Bundle for {Plugin}@{Version}: {Bytes} byte(s) fetched from {Artifact}, "
                                + "digest-verified", pluginId, version, receipt.Size, artifact);
                            _bootProgress?.BundleDownloaded(pluginId, version, receipt.Size,
                                Stopwatch.GetElapsedTime(started));
                            return new FetchResult(archive, BundleAdoptionKind.Adopted);
                        })
                        .Do(_ => { }, _ => archive.Dispose());
                });
        })
        .Catch((OciDigestMismatchException ex) =>
        {
            _logger?.LogWarning(
                "Bundle for {Plugin}@{Version} from {Artifact} REFUSED — the registry served bytes "
                + "hashing to {Actual}, not {Expected}; nothing landed. {Consequence}",
                pluginId, version, artifact, ex.Actual, ex.Expected, MissConsequence("will compile"));
            return Observable.Return(new FetchResult(null, BundleAdoptionKind.ArtifactRefused, ex.Message));
        })
        .Catch((Exception ex) =>
        {
            // Not thrown, for the same reason the HTTP route does not throw: a registry that is
            // down or refusing must not fail the INSTALL that asked. Cause in the message (Plugins#959).
            _logger?.LogWarning(ex,
                "Bundle fetch for {Plugin}@{Version} from {Artifact} failed — {Consequence}. Cause: {Cause}",
                pluginId, version, artifact, MissConsequence("will compile"), ex.Message);
            return Observable.Return(new FetchResult(null, BundleAdoptionKind.FetchFailed,
                $"artifact fetch from {artifact} failed: {ex.Message}",
                Transient: TransientRegistryFailure.IsTransient(ex)));
        });
    }

    /// <summary>
    /// The HTTP bundle route — <c>GET {registry}/api/plugins/bundles/{plugin}/{version}</c> in
    /// this instance's lane — received with every stage bounded by <see cref="Receive"/>.
    /// Internal rather than private so the three refusals can be exercised against a real socket
    /// without an archive that also has to seed.
    /// </summary>
    internal IObservable<FetchResult> DownloadOverHttp(string pluginId, string version) =>
        // 🚨 The consumer asks IN ITS OWN LANE (#1751): the registry resolves each NodeType's
        // assembly through that type's Release node for exactly this (identity, architecture)
        // pair, so a deployment whose lane is not the registry's own can still be served the
        // moment a bake for its lane is recorded. Omitting them would make the registry answer
        // for ITS lane and silently hand back bytes this instance must then decline.
        DownloadOverHttpAt(pluginId, version, BundleUrl(pluginId, version), sealedDownload: false);

    /// <summary>
    /// One HTTP bundle transfer from <paramref name="url"/> — the ordinary route or the sealed
    /// download (<see cref="SealedBundleUrl"/>), which differ only in the URL and in what a 404 means.
    /// </summary>
    private IObservable<FetchResult> DownloadOverHttpAt(string pluginId, string version, string url, bool sealedDownload) =>
        _credential.SelectMany(token => _httpPool.Invoke(async ct =>
        {
            using var request = Request(token, HttpMethod.Get, url);
            // 🚨 CONDITIONAL: the registry's archive for this URL is content-addressed and stated with
            // a strong ETag, so when this instance already holds those bytes it asks only whether
            // they are still current. A 304 is "keep the local bytes" — no archive is built or sent.
            var kept = _bodyCache.Value;
            var heldTag = kept.HeldTag(url);
            if (heldTag is not null)
                request.Headers.TryAddWithoutValidation("If-None-Match", heldTag);
            var receipt = await Receive(request, $"Bundle for {pluginId}@{version}", NewArchive, ct)
                .ConfigureAwait(false);

            if (receipt.Status == System.Net.HttpStatusCode.NotModified && heldTag is not null)
            {
                var local = kept.OpenBody(url);
                if (local is not null)
                {
                    _logger?.LogInformation(
                        "Bundle for {Plugin}@{Version}: 304 from {Registry} in {Elapsed} ms — keeping the {Bytes} local byte(s)",
                        pluginId, version, _registryUrl, (long)receipt.Elapsed.TotalMilliseconds, local.Length);
                    return new FetchResult(local, BundleAdoptionKind.Adopted, ETag: heldTag);
                }

                // The held body vanished between the tag read and now: a transient, the next fetch is unconditional.
                return new FetchResult(null, BundleAdoptionKind.FetchFailed,
                    $"HTTP 304 from {_registryUrl} but the local copy could not be read", Transient: true);
            }

            if (receipt.Status == System.Net.HttpStatusCode.NotFound && sealedDownload)
            {
                // Not a miss of the package: the registry seals nothing for this identity that lists
                // it, or predates the sealed download altogether. The caller takes the ordinary route.
                _logger?.LogInformation(
                    "Sealed bundle for {Plugin}@{Version}: {Registry} serves none for {Identity}/{Architecture} "
                    + "(HTTP 404 — nothing sealed lists the package, or the registry predates the sealed download)",
                    pluginId, version, _registryUrl, PrebuiltAssemblySeeder.LiveFrameworkMvid, ReleaseArchitecture.Live);
                return new FetchResult(null, BundleAdoptionKind.NotServed,
                    $"{_registryUrl} seals nothing for {PrebuiltAssemblySeeder.LiveFrameworkMvid}/"
                    + $"{ReleaseArchitecture.Live} that lists {pluginId}");
            }

            if (receipt.Status == System.Net.HttpStatusCode.NotFound)
            {
                _logger?.LogInformation(
                    "No prebuilt bundle for {Plugin}@{Version} at {Registry} — {Consequence}",
                    pluginId, version, _registryUrl, MissConsequence("will compile"));
                return new FetchResult(null, BundleAdoptionKind.NotServed,
                    $"the registry advertises {pluginId}@{version} but serves no bytes for "
                    + $"{PrebuiltAssemblySeeder.LiveFrameworkMvid}/{ReleaseArchitecture.Live}");
            }

            if (!receipt.IsSuccess)
            {
                // 🚨 Not thrown: a registry that is down, rate-limiting or has revoked
                // this install's grant must not fail the INSTALL. Compiling is the correct
                // fallback and it always works; turning a distribution hiccup into an install
                // failure trades a slow success for a hard error.
                _logger?.LogWarning(
                    "Bundle fetch for {Plugin}@{Version} failed ({Status}) — {Consequence}",
                    pluginId, version, (int)receipt.Status, MissConsequence("will compile"));
                return new FetchResult(null, BundleAdoptionKind.FetchFailed,
                    $"HTTP {(int)receipt.Status} from {_registryUrl}",
                    Transient: TransientRegistryFailure.IsTransient(receipt.Status));
            }

            // 🚨 WHAT THIS TRANSFER MOVED, AND HOW FAST — the measurement whose absence made #4528
            // unanswerable. Eighteen adopts failed across 2026-09-15/16 leaving only "The operation
            // has timed out", with no byte count and no elapsed time anywhere in the fleet: nothing
            // could say whether the budget was exceeded by a LARGE BUNDLE or by a SLOW REGISTRY, and
            // those want opposite fixes.
            _logger?.LogInformation(
                "Bundle for {Plugin}@{Version}: {Bytes} byte(s) over HTTP from {Registry} in "
                + "{Elapsed} ms ({Throughput} KiB/s)",
                pluginId, version, receipt.Archive.Length, _registryUrl,
                (long)receipt.Elapsed.TotalMilliseconds,
                ThroughputKibPerSecond(receipt.Archive.Length, receipt.Elapsed));
            _bootProgress?.BundleDownloaded(pluginId, version, receipt.Archive.Length, receipt.Elapsed);

            if (!string.IsNullOrEmpty(receipt.ETag))
                await kept.Keep(url, receipt.ETag, receipt.Archive.FromStart(), ct).ConfigureAwait(false);

            return new FetchResult(receipt.Archive, BundleAdoptionKind.Adopted, ETag: receipt.ETag);
        }));

    /// <summary>
    /// The HTTP bundle route's URL for one version, asked IN THIS INSTANCE'S LANE (identity,
    /// architecture, line) — the one spelling the download and the body cache share, so a tag held
    /// for it is the tag of exactly these bytes.
    /// </summary>
    private string BundleUrl(string pluginId, string version) => BundleUrl(pluginId, version, segment: null);

    /// <summary>
    /// The registry's SEALED download for one version (<c>{prefix}/sealed/{plugin}/{version}</c>, the
    /// registry's <c>PluginBundleEndpoints.SealedDownloadSegment</c>), asked in this instance's lane:
    /// only the bytes a publication sealed for this framework identity, with the source fingerprints
    /// their producer wrote — never the registry's own build. See <see cref="AdoptSealed"/>.
    /// </summary>
    internal string SealedBundleUrl(string pluginId, string version) => BundleUrl(pluginId, version, SealedSegment);

    /// <summary>The path segment of the registry's sealed download route.</summary>
    internal const string SealedSegment = "sealed";

    private string BundleUrl(string pluginId, string version, string? segment) =>
        $"{_registryUrl}{RoutePrefix}"
        + (segment is null ? "" : "/" + segment)
        + $"/{Uri.EscapeDataString(pluginId)}"
        + $"/{Uri.EscapeDataString(version)}"
        + $"?identity={Uri.EscapeDataString(PrebuiltAssemblySeeder.LiveFrameworkMvid)}"
        + $"&arch={Uri.EscapeDataString(ReleaseArchitecture.Live)}"
        // The line too: the registry resolves the version from THIS line's shelf.
        + LineParameter;

    /// <summary>
    /// The registry's strong <c>ETag</c> for the bytes this process holds for one version on the HTTP
    /// route, or null when it holds none (or the registry stated no tag). The route's archive is
    /// content-addressed, so a rebake under an UNCHANGED version and URL is a new tag — the one
    /// identity of the bytes a consumer can read without an OCI artifact.
    /// </summary>
    internal string? HeldBytesTag(string pluginId, string version) =>
        _bodyCache.Value.HeldTag(BundleUrl(pluginId, version));

    /// <summary>
    /// Asks the registry which bytes it serves for one version NOW, conditionally: with the tag this
    /// process holds, an unchanged archive is a 304 and nothing is sent; a changed one is downloaded
    /// once and kept, so the adoption that follows is answered from the cache. Emits the registry's
    /// tag, or null when the transfer did not complete or the registry stated none — a null is "not
    /// known", never "unchanged".
    /// </summary>
    internal IObservable<string?> CurrentBytesTag(string pluginId, string version) =>
        DownloadOverHttp(pluginId, version)
            .Select(result =>
            {
                // Only the tag is wanted; the body, when there is one, is already kept.
                using var archive = result.Bytes;
                return archive is null || string.IsNullOrEmpty(result.ETag) ? null : result.ETag;
            });

    /// <summary>One registry transfer that ran to the end of its body: the status the registry
    /// answered, the body, and how long the whole transfer took from the request going out.</summary>
    internal sealed record TransferReceipt(
        System.Net.HttpStatusCode Status, SpooledBundle Archive, TimeSpan Elapsed, string? ETag = null)
    {
        /// <summary>A 2xx answer.</summary>
        public bool IsSuccess => (int)Status is >= 200 and < 300;
    }

    /// <summary>Bytes of the body that have arrived so far — shared between the copy and the
    /// failure line, so a transfer cut by the CALLER still reports how far it got.</summary>
    private sealed class TransferProgress
    {
        public long Received;
    }

    /// <summary>
    /// 🚨 THE ONE PLACE A REGISTRY TRANSFER IS RECEIVED, and every stage of it is bounded HERE, by
    /// this client — never left to the transport pipeline or to the caller (#4528).
    ///
    /// <para>A transfer has three ways to fail that want three different remedies, and until this
    /// method existed the fleet could name none of them: the registry <b>never begins a response</b>
    /// (anything before the first byte — the connection, the handshake or the registry; #4963 is the registry, told apart by its fast `/api/version`), the body <b>goes quiet
    /// mid-transfer</b> (the transport — the byte count says how far it got), or the body is
    /// <b>larger than this client accepts</b> (the archive — the remedy is a smaller or resumable
    /// bundle). Each is refused with a <see cref="BundleTransferException"/> naming its
    /// <see cref="BundleTransferStage"/>, the registry, the elapsed time and the byte counts.</para>
    ///
    /// <para>The two stall bounds are bounds on SILENCE, never on total duration: the response
    /// start gets <see cref="StallBudget"/> from the request going out, and every chunk of the body
    /// that arrives resets a deadline of the same length. A large transfer still making progress is
    /// never cut off — the defect #4549 removed — while one that goes quiet fails and says so. The
    /// size bound is the one the buffering read always carried
    /// (<see cref="HttpClient.MaxResponseContentBufferSize"/>), re-established explicitly because
    /// streaming had removed it; a declared <c>Content-Length</c> over it is refused before a byte
    /// is read, an undeclared body is refused the moment it exceeds it.</para>
    ///
    /// <para>🚨 The clock starts BEFORE the request, not after the headers land. The case this
    /// exists to illuminate is "the registry never answered", and a clock started after
    /// <c>SendAsync</c> returns cannot see it. On any failure the line below records what HAD
    /// arrived and lets the fault through UNTOUCHED — never swallowed to produce a log line — and
    /// it names the registry, because an instance may have several configured.</para>
    /// </summary>
    private async Task<TransferReceipt> Receive(
        HttpRequestMessage request, string transfer, Func<SpooledBundle> destination, CancellationToken ct)
    {
        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        var progress = new TransferProgress();
        long? declared = null;
        SpooledBundle? archive = null;
        try
        {
            using var resp = await BeginResponse(request, transfer, startedAt, ct).ConfigureAwait(false);

            declared = resp.Content.Headers.ContentLength;
            var bound = TransferByteBound;
            if (declared > bound)
                throw new BundleTransferException(
                    BundleTransferStage.OverSize, transfer, _registryUrl,
                    System.Diagnostics.Stopwatch.GetElapsedTime(startedAt), 0, declared, bound);

            await using var body = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            // A refusal's body is a sentence, not an archive.
            archive = resp.IsSuccessStatusCode ? destination() : SpooledBundle.InMemory();
            await CopyStallBounded(body, archive.FromStart(), transfer, declared, bound, progress, startedAt, ct)
                .ConfigureAwait(false);

            return new TransferReceipt(
                resp.StatusCode, archive, System.Diagnostics.Stopwatch.GetElapsedTime(startedAt),
                resp.Headers.ETag?.ToString());
        }
        catch (Exception ex)
        {
            archive?.Dispose();
            _logger?.LogWarning(
                "{Transfer} over HTTP from {Registry} did NOT complete after {Elapsed} ms — "
                + "{Received} of {Declared} byte(s) had arrived. Cause: {Cause}",
                transfer, _registryUrl,
                (long)System.Diagnostics.Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds,
                progress.Received, declared?.ToString() ?? "an undeclared number of",
                ex.Message);
            throw;
        }
    }

    /// <summary>
    /// The RESPONSE-START stage: headers first, never the buffering default — with
    /// <c>ResponseContentRead</c> the whole archive is downloaded inside <c>SendAsync</c> and a
    /// budget over it measures (size ÷ throughput) rather than "is the registry answering?"
    /// (#4528). The one clock here is <see cref="StallBudget"/>, armed before the request goes out.
    ///
    /// <para>🚨 The filter reads the STALL token, not the exception's type: a host's transport
    /// pipeline may carry its own attempt timeout of the same length, and when its timer wins the
    /// race by a millisecond the pipeline retries, that retry is cancelled by this clock, and what
    /// surfaces is whatever the pipeline chose to throw. "This client's budget expired and the
    /// caller's did not" is the diagnosis in every one of those orderings, so that is what is
    /// tested.</para>
    /// </summary>
    private async Task<HttpResponseMessage> BeginResponse(
        HttpRequestMessage request, string transfer, long startedAt, CancellationToken ct)
    {
        using var start = CancellationTokenSource.CreateLinkedTokenSource(ct);
        start.CancelAfter(StallBudget);
        try
        {
            return await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, start.Token)
                .ConfigureAwait(false);
        }
        catch (Exception) when (start.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new BundleTransferException(
                BundleTransferStage.NoResponse, transfer, _registryUrl,
                System.Diagnostics.Stopwatch.GetElapsedTime(startedAt), 0, null,
                (long)StallBudget.TotalSeconds);
        }
    }

    /// <summary>
    /// The BODY stage: bounded on SILENCE and on SIZE, never on total duration (#4528 review).
    ///
    /// <para>Reading headers first takes the body outside the transport's attempt policy, which is
    /// the point — but it would also leave the read bounded by nothing on the callers that have no
    /// operation deadline of their own. <c>RegistryUpdateReconciler</c> wraps its adopt in
    /// <c>PerPackageAdoptBudget</c>; <c>CatalogLayoutAreas.InstallPackage</c> (the manual click) and
    /// <c>InstanceAutoRegistrationService</c> (the default install) do NOT, so a registry that sends
    /// headers and then stops would hang them indefinitely. A hang is worse than a failure
    /// (Plugins#959), and trading one for the other would be no fix at all.</para>
    ///
    /// <para>So the deadline is reset by every chunk that ARRIVES: a transfer still making progress
    /// is never cut off however large it is — which is the whole defect being removed — while one
    /// that goes quiet for <see cref="StallBudget"/> fails, says so, and reports the byte count it
    /// reached. The size bound is checked per chunk for the undeclared case; a declared length is
    /// refused before the first read, in <see cref="Receive"/>.</para>
    /// </summary>
    private async Task CopyStallBounded(
        System.IO.Stream source, System.IO.Stream destination, string transfer,
        long? declared, long bound, TransferProgress progress, long startedAt, CancellationToken ct)
    {
        var rented = System.Buffers.ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stall.CancelAfter(StallBudget);
            while (true)
            {
                int read;
                try
                {
                    read = await source.ReadAsync(rented.AsMemory(), stall.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stall.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    // The stall budget, not the caller: named, because "the registry stopped
                    // sending" and "somebody cancelled" are different diagnoses.
                    throw new BundleTransferException(
                        BundleTransferStage.StalledMidBody, transfer, _registryUrl,
                        System.Diagnostics.Stopwatch.GetElapsedTime(startedAt), progress.Received,
                        declared, (long)StallBudget.TotalSeconds);
                }
                if (read == 0)
                    return;
                if (progress.Received + read > bound)
                    throw new BundleTransferException(
                        BundleTransferStage.OverSize, transfer, _registryUrl,
                        System.Diagnostics.Stopwatch.GetElapsedTime(startedAt), progress.Received + read,
                        declared, bound);
                await destination.WriteAsync(rented.AsMemory(0, read), ct).ConfigureAwait(false);
                progress.Received += read;
                // Progress resets the clock — this bounds silence, never total size.
                stall.CancelAfter(StallBudget);
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>How long a transfer may send NOTHING before it is abandoned — before its headers
    /// and between its chunks alike. Deliberately the same 120 s the transport pipeline's attempt
    /// budget allows, because it bounds the same property — the registry being responsive — and
    /// deliberately NOT a bound on the transfer's total duration, which is the bound #4528
    /// removed. <see cref="StallBudget"/> is the per-instance value; this is its default.</summary>
    internal static readonly TimeSpan TransferStallBudget = TimeSpan.FromSeconds(120);

    /// <summary>The byte bound in force: the test override, or the transport's own buffer bound —
    /// exactly what the buffering read used to enforce.</summary>
    private long TransferByteBound => MaxTransferBytes ?? _http.MaxResponseContentBufferSize;

    /// <summary>
    /// Transfer rate in KiB/s, or <c>0</c> when the elapsed time is too small to divide by — a
    /// reported rate must never be an artefact of a near-zero denominator.
    /// </summary>
    internal static long ThroughputKibPerSecond(long bytes, TimeSpan elapsed)
        => elapsed.TotalSeconds <= 0.001 ? 0 : (long)(bytes / 1024d / elapsed.TotalSeconds);

    /// <summary>
    /// Reads the archive and seeds each assembly, one after another.
    ///
    /// <para><see cref="Observable.Concat{TSource}(IObservable{IObservable{TSource}})"/> rather than
    /// Merge: each seed writes the NodeType node through its owning hub, and letting them overlap
    /// buys nothing (the writes serialise there anyway) while making the log order meaningless.</para>
    /// </summary>
    private IObservable<int> SeedAll(string pluginId, SpooledBundle archive) =>
        // Not atomic: one decompression per manifest assembly, checked between them.
        archive.Reading(spooled => _httpPool.InvokeBlocking(ct => BundleReader.Read(spooled.FromStart(), null, ct)))
            .SelectMany(payload =>
            {
                var (manifest, assemblies) = payload;

                if (PrebuiltAssemblySeeder.DeclineReason(manifest?.FrameworkMvid) is { } reason)
                {
                    _logger?.LogInformation(
                        "Bundle for {Plugin} DECLINED whole: {Reason} — {Consequence}",
                        pluginId, reason, MissConsequence("compiling instead"));
                    return Miss(pluginId, BundleAdoptionKind.BundleDeclined, reason);
                }

                // 🚨 The producer's per-type MISSES (#1751), surfaced here rather than only in the
                // registry's log: this is the consumer side of "a fetch miss must stay loud and
                // countable". Without it a bundle that resolved nothing for this lane looks exactly
                // like a package that has no NodeTypes, and the compile that follows looks like
                // normal behaviour rather than a regression in the distribution lane.
                // A DECLARED-BUT-NOT-SERVED module (`module '<name>': not served — …`) names no NodeType: it
                // explains an empty bundle (below) but is not NodeType coverage, so it must
                // neither warn as one nor fail a require-prebuilt adoption of types that DID arrive.
                if (manifest?.Misses?.Where(m => !BundleReader.IsModuleNotServedMiss(m)).ToArray()
                    is { Length: > 0 } misses)
                {
                    // The consequence half of the line must tell the truth PER MODE: on a default
                    // mesh the unresolved types compile here; on a require-prebuilt mesh the very
                    // next statement fails the adoption instead (Copilot on #2198).
                    _logger?.LogWarning(
                        "Bundle for {Plugin}: the registry could resolve NO artifact for {Missed} "
                        + "NodeType(s) on framework {Identity}/{Architecture} — {Consequence}: {Misses}",
                        pluginId, misses.Length, PrebuiltAssemblySeeder.LiveFrameworkMvid,
                        ReleaseArchitecture.Live,
                        MissConsequence("they will be compiled here"),
                        string.Join(" | ", misses));
                    // 🚨 PARTIAL coverage fails a require-prebuilt mesh just like a whole-bundle
                    // miss, and it fails BEFORE any of the resolved assemblies are seeded: the
                    // unresolved types would otherwise compile at first access — the exact silent
                    // fallback the flag forbids — and a half-seeded package would make the retry
                    // after the rebake harder to reason about, not easier.
                    if (_requirePrebuilt)
                        return Miss(pluginId, BundleAdoptionKind.NoAssemblies,
                            $"the registry resolved no artifact for {misses.Length} NodeType(s): "
                            + string.Join(" | ", misses));
                }

                if (assemblies.Count == 0)
                {
                    // 🚨 "The bundle has no NodeTypes" and "the bundle's NodeTypes failed to
                    // arrive" are the same observation with opposite meanings, and they were the
                    // same return value until #3768: a module-only package (AI, Anthropic, Maps,
                    // Chat, Mcp, …) always resolves to zero assemblies, its module lands correctly
                    // through the separate ModuleLandingService path, and it was still recorded as
                    // "content the registry was meant to serve is compiled here instead". On
                    // memex.systemorph.com that was 13 of 25 attempts, holding bundle_adoption at
                    // Degraded permanently on a portal with nothing wrong with it — and this is the
                    // instrument three open delivery issues are triaged with.
                    //
                    // 🚨 The distinction is drawn from a POSITIVE DECLARATION in the manifest — the
                    // package says it ships a module, or content — never from the absence of
                    // assemblies. Inferring "no assemblies ⇒ nothing was expected" would silence
                    // the real defect of a producer shipping an empty archive, which is exactly the
                    // fail-closed direction this enum was split up to preserve. A bundle that
                    // declares nothing at all stays NoAssemblies, and stays a miss.
                    if (BundleOffering.ClassifyEmpty(manifest)
                        is BundleAdoptionKind.NothingToAdopt)
                    {
                        var offering = BundleOffering.OfferingOf(manifest);
                        _logger?.LogInformation(
                            "Bundle for {Plugin} declares no NodeTypes ({Offering}) — nothing to "
                            + "adopt, and nothing is compiled here in its place", pluginId, offering);
                        return Nothing(pluginId, $"the package ships {offering}, no NodeTypes");
                    }

                    // 🚨 #7181 — EVERY reason the producer stated, NodeType misses included.
                    var why = BundleOffering.StatedReasons(manifest);
                    _logger?.LogInformation(
                        "Bundle for {Plugin} carried no assemblies{Why} — {Consequence}", pluginId,
                        why, MissConsequence("compiling instead"));
                    return Miss(pluginId, BundleAdoptionKind.NoAssemblies,
                        "the bundle carried no assemblies" + why);
                }

                // 🚨 MeshWeaver#10011 — the same decision and the same measurement the published share
                // applies (PrebuiltAdoptionPolicy). This lane used to compare versions only: a NEWER
                // producer was declined whole, and a manifest that named NO producer (which is what the
                // registry served) was adopted unmeasured, as if unknown meant older. 25 NodeTypes
                // compiled on a newer platform landed that way and called a member this one lacks.
                var live = PrebuiltAdoptionPolicy.LiveOf(_hub.ServiceProvider);
                var decision = PrebuiltAdoptionPolicy.Decide(
                    PrebuiltAdoptionPolicy.Resolve(_hub.ServiceProvider), CandidateOf(manifest!), live);
                if (!decision.Adopts)
                {
                    _logger?.LogWarning(
                        "Bundle for {Plugin} DECLINED whole: {Reason} — {Consequence}",
                        pluginId, decision.Reason, MissConsequence("compiling instead"));
                    return Miss(pluginId, BundleAdoptionKind.BundleDeclined, decision.Reason);
                }
                var closure = PrebuiltAdoptionPolicy.ClosureOf(manifest!);
                var surface = RunningSurface();

                return assemblies
                    .Select(a => Measured(a, pluginId, decision, closure, surface, live) is { } refused
                        ? Observable.Return((a.NodePath, Outcome: refused))
                        : PrebuiltAssemblySeeder.SeedDetailed(
                        _hub, a.NodePath, a.Assembly, a.Pdb, manifest!.FrameworkMvid, _logger,
                        a.Dependencies,
                        // 🚨 #2813 — the producer's source fingerprint, or null from a legacy
                        // bundle. It is what lets the owning hub REFUSE bytes that were not built
                        // from the source this mesh holds. Dropping it here is not a degradation
                        // that shows up anywhere: the adoption still succeeds, the node still reads
                        // compilationStatus Ok with matching compiledSources, and last week's code
                        // runs against today's data.
                        a.SourceFingerprint,
                        // #3583 — the module version THESE bytes were built at, for the
                        // compatibility rule the owner applies when the source later moves past
                        // them. 🚨 #6831 — per assembly, never the bundle's label: a registry's
                        // own-lane serve can carry an older build under a newer package version.
                        a.ModuleVersion,
                        // #4280 — WHICH sources (and which @@-includes) the bytes were built from,
                        // so the owner can tell a live set still arriving from one that moved.
                        a.SourcePaths,
                        a.SourceIncludes,
                        // The bytes' platform RANGE (policy platform-backwards-compatibility):
                        // declined loudly outside floor..ceiling, never adopted. Bytes that crossed
                        // the floor on the measurement are stamped with the RUNNING build, the one
                        // they were verified to bind on.
                        PrebuiltAdoptionPolicy.StampedPlatformVersion(
                            decision, live.PlatformVersion, manifest.ProducerPlatformVersion),
                        manifest.PlatformCeiling)
                        // The producer's dependency edges for the build the record now serves
                        // (Doc/Architecture/DependencyGraph → adopted prebuilts). Never changes the verdict.
                        .SelectMany(outcome => PrebuiltAssemblySeeder.WithAdoptedEdges(_hub, a.NodePath, a.DependencyEdges, outcome, _logger))
                        // 🚨 The per-assembly outcome is KEPT, not collapsed to covered/not: a partial
                        // adoption has to say WHY each declined assembly was declined, and this is the
                        // only place that knows.
                        .Select(outcome => (a.NodePath, Outcome: outcome)))
                    .Concat()
                    .ToList()
                    .Do(seeded =>
                    {
                        var count = seeded.Count(s => PrebuiltAssemblySeeder.IsCovered(s.Outcome));
                        _logger?.LogInformation(
                            "Bundle for {Plugin}: adopted {Adopted}/{Total} prebuilt assemblies",
                            pluginId, count, assemblies.Count);
                        // The decline reasons, each with ONE example type, for the log — /health
                        // carries the counts only (it names packages, never nodes: #4258).
                        foreach (var reason in seeded
                                     .Where(s => !PrebuiltAssemblySeeder.IsCovered(s.Outcome))
                                     .GroupBy(s => BundleOffering.DeclineLabel(s.Outcome), StringComparer.Ordinal))
                            _logger?.LogInformation(
                                "Bundle for {Plugin}: {Count} assembly/assemblies declined on {Reason} "
                                + "(e.g. {Example}) — compiling instead",
                                pluginId, reason.Count(), reason.Key, reason.First().NodePath);
                        // 🚨 #7401 — a MIXED package whose module the registry declared but did not
                        // serve. The NodeTypes above arrived, so the empty-bundle branch that names
                        // this reason was never reached, and the miss was dropped: the outcome read
                        // as a clean adoption while the package's runtime module was absent.
                        var modulesNotServed = BundleOffering.ModulesNotServed(manifest);
                        if (!modulesNotServed.IsEmpty)
                            _logger?.LogWarning(
                                "Bundle for {Plugin}: its NodeTypes arrived but the registry did not serve "
                                + "its runtime module — it is not in this bundle (an earlier landed generation "
                                + "keeps running; nothing compiles in its place): {Misses}",
                                pluginId, string.Join(" | ", modulesNotServed));
                        // 🚨 A PARTIAL adoption is recorded as the partial thing it is. Rounding
                        // "adopted 3 of 12" up to "adopted" is how a regression hides inside a
                        // success — the other nine are compiled here, which is precisely the cost
                        // this lane exists to remove.
                        _ledger?.Record(BundleOffering.AdoptedOutcome(
                            pluginId, _registryUrl, seeded.Select(s => s.Outcome).ToArray(), manifest));
                    })
                    .Select(seeded => seeded.Count(s => PrebuiltAssemblySeeder.IsCovered(s.Outcome)));
            });

    /// <summary>
    /// Runs the link check <paramref name="decision"/> calls for over one payload; null when it may be
    /// seeded, else the outcome to record. Named loudly, with the missing member: the type keeps the
    /// build it serves (or compiles), and this line is the only place that says why.
    /// </summary>
    private PrebuiltAssemblySeeder.SeedOutcome? Measured(
        BundleReader.Payload payload, string pluginId, AdoptionDecision decision,
        IReadOnlySet<string> closure, Lazy<ModulePlatformSurface> surface, PrebuiltAdoptionPolicy.Live live)
    {
        var verdict = PrebuiltAdoptionPolicy.Measure(
            decision, payload.Assembly, payload.NodePath, closure, surface, live);
        if (verdict.Adopts)
            return null;
        _logger?.LogWarning(
            "Bundle for {Plugin}: {NodePath} NOT adopted ({Verdict}): {Reason}",
            pluginId, payload.NodePath, verdict.Verdict, verdict.Reason);
        return PrebuiltAssemblySeeder.SeedOutcome.DeclinedUnlinkable;
    }

    // Per-REQUEST auth header — never on the client: _http can be the process-wide SharedHttp, and
    // mutating its DefaultRequestHeaders would leak this registry's token to every other registry.
    private static HttpRequestMessage Request(string token, HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url);
        if (token.Length > 0)
            request.Headers.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue(
                    PluginRegistryTokens.Scheme, token);
        return request;
    }
}
