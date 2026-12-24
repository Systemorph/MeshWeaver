using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Text.Json;
using System.Text.RegularExpressions;
using MeshWeaver.Compiler;
using MeshWeaver.ContentCollections;
using MeshWeaver.Data;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using MeshWeaver.NuGet;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Lsp = MeshWeaver.Mesh.Services.LanguageServer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MeshWeaver.Graph.Configuration;

/// <summary>
/// Service that compiles and caches MeshNode assemblies on-demand.
/// Combines code generation (via DynamicMeshNodeAttributeGenerator) with Roslyn compilation.
/// Implements IMeshNodeCompilationService from MeshWeaver.Mesh.Contract.
/// </summary>
internal class MeshNodeCompilationService(
    ICompilationCacheService cacheService,
    IOptions<CompilationCacheOptions> cacheOptions,
    IMessageHub hub,
    INuGetAssemblyResolver nugetResolver,
    ILogger<MeshNodeCompilationService> logger,
    IAssemblyStore? assemblyStore = null)
    : IMeshNodeCompilationService
{
    private readonly IAssemblyStore _assemblyStore = assemblyStore ?? NullAssemblyStore.Instance;
    private readonly CompilationCacheOptions _cacheOptions = cacheOptions.Value ?? new CompilationCacheOptions();
    private readonly Action<CSharpCompilation, Exception>? _captureEmitFailure =
        EmitReferenceCaptureScheduler.ForCi(hub);

    // Which build of each source generator this service's compiles loaded, and for which NodeType:
    // a second, different build is refused naming both (#7444). An instance on this mesh singleton.
    private readonly SourceGeneratorLedger _generatorLedger = new();

    // Compile pool for the bare-async leaf (CompilationInputs assembly): a plain
    // Observable.FromAsync deadlocks under a blocking subscriber because SubscribeOn
    // only moves the subscribe, not the await continuation. The pool runs the leaf
    // with ConfigureAwait(false) behind a concurrency gate. Falls back to the
    // unbounded pool when no registry is wired (e.g. tests outside DI).
    private readonly IIoPool _ioPool =
        hub.ServiceProvider.GetService<IoPoolRegistry>()?.Get(IoPoolNames.Compile)
        ?? IoPool.Unbounded;

    // The CPU lane (IoPoolNames.CompileCpu): the Roslyn half of every compile, on a bounded set of
    // DEDICATED threads. Unbounded fallback only when no registry is wired (DI-less tests).
    private readonly IIoPool _cpuLane =
        hub.ServiceProvider.GetService<IoPoolRegistry>()?.Get(IoPoolNames.CompileCpu)
        ?? IoPool.Unbounded;

    // The file-system lane: where the hydration shortcut's load (blocking file IO + reflection) runs
    // when it first has to wait for a package resolution — see GetConfigurationsFromExistingAssembly.
    private readonly IIoPool _fileSystemPool =
        hub.ServiceProvider.GetService<IoPoolRegistry>()?.Get(IoPoolNames.FileSystem)
        ?? IoPool.Unbounded;

    // The HTTP lane: package resolution for a LOAD (BuildPackageProbing). Not the Compile lane — a
    // kernel script holds a Compile slot while it waits for a NodeType to activate, and activation
    // must never queue behind its own callers.
    private readonly IIoPool _httpPool =
        hub.ServiceProvider.GetService<IoPoolRegistry>()?.Get(IoPoolNames.Http)
        ?? IoPool.Unbounded;

    /// <summary>
    /// Arms the package probe for the build at <paramref name="assemblyLocation"/> from the
    /// references it recorded (<see cref="BuildPackageProbing"/>) — on EVERY load of an already-built
    /// assembly, so it loads on a replica that never compiled it and after a restart.
    /// </summary>
    private IObservable<Unit> ArmPackageProbing(
        string assemblyLocation, IReadOnlyList<NuGetPackageReference> recorded)
        => BuildPackageProbing.Arm(
            assemblyLocation, recorded, cacheService, nugetResolver, _httpPool,
            _cacheOptions.AssemblyLoadTimeout, logger);

    // 🚨 Offload the compile to the ThreadPool via Task.Run — NOT the IoPool. Two reasons the
    // IoPool ("the correct abstraction") fails for this leaf:
    //   1. Its SemaphoreSlim gate serialises the compile against itself (activity-driven +
    //      GetCompilationPathRequest-driven compiles both acquire the Compile pool gate; the
    //      synchronous single-flight in-memory compile re-enters / parks on WaitAsync — an idle
    //      wait, the dotnet-stack signature).
    //   2. SubscribeOn + ConfigureAwait(false) hop threads, which DROPS the AccessService
    //      identity the same way Task.Run does — see below.
    // Task.Run schedules on TaskScheduler.Default (ThreadPool): no gate, no re-entrancy, and the
    // continuation never captures the action-block TaskScheduler the way Task.ToObservable() does.
    //
    // 🚨 RE-ESTABLISH THE LOGIN. The handler ran the compile under ImpersonateAsSystem so its
    // source reads + WriteToParent bypass the caller's per-node permissions. Task.Run hops to a
    // fresh ThreadPool thread where the AccessService identity (AsyncLocal) does NOT flow, and the
    // handler's Impersonate scope is long disposed by the time this runs. Without re-impersonating,
    // the source reads run unauthenticated and stall until the next 45s sync-stream heartbeat
    // re-delivers the content — the ~42s freeze. Impersonate INSIDE the async lambda so the scope
    // spans every await of the compile.
    private IObservable<T> OnThreadPool<T>(Func<Task<T>> asyncWork)
        => OnThreadPoolCore(() => Task.Run(async () =>
        {
            var accessService = hub.ServiceProvider.GetService<AccessService>();
            using (accessService?.ImpersonateAsSystem())
                return await asyncWork();
        }));

    // Synchronous heavy work (Roslyn Emit + assembly load + reflection). Run it on a
    // DEDICATED long-running thread via CompileThread.Run — NOT the ThreadPool. A Roslyn Emit
    // is multi-second, CPU-bound, synchronous work; on Task.Run it pins a ThreadPool worker
    // thread for its whole duration, and a burst of compiles starves the reactive continuations
    // (which also run on the ThreadPool, growing only ~1-2 threads/s) that deliver every
    // cross-hub response — the bulk-only "different test times out each run" flake class. The
    // dedicated thread keeps the compile's CPU off the pool the actor/reactive scheduler needs.
    // Same no-gate / no-captured-scheduler / ExecutionContext-flows (AccessService identity)
    // guarantees as Task.Run — see CompileThread.
    private IObservable<T> OnThreadPool<T>(Func<T> syncWork)
        => OnThreadPoolCore(() => CompileThread.Run(() =>
        {
            var accessService = hub.ServiceProvider.GetService<AccessService>();
            using (accessService?.ImpersonateAsSystem())
                return syncWork();
        }));

    // Shared bridge: subscribe a Task<T>-producing leaf into the observable contract, hopping the
    // OnNext/OnError onto the continuation via ExecuteSynchronously on TaskScheduler.Default so the
    // calling hub's action-block scheduler is never captured. See the class-level note above on why
    // this path uses Task.Run and NOT the IoPool (the Compile pool's gate deadlocks the compile
    // against itself; the thread-hop also drops the AccessService identity — re-established inside).
    private static IObservable<T> OnThreadPoolCore<T>(Func<Task<T>> start)
        => Observable.Create<T>(observer =>
        {
            start().ContinueWith(
                t =>
                {
                    if (t.IsFaulted) observer.OnError(t.Exception!.GetBaseException());
                    else if (t.IsCanceled) observer.OnError(new OperationCanceledException());
                    else { observer.OnNext(t.Result); observer.OnCompleted(); }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return Disposable.Empty;
        });

    /// <summary>
    /// 🚨 WALL-CLOCK BOUND on one leg of the compile pipeline, with the leg NAMED in the
    /// failure. Companion to <see cref="SnapshotSources"/>'s
    /// <see cref="CompilationCacheOptions.SourceSnapshotTimeout"/> and there for exactly the
    /// same reason: the compile subscription is the ONLY component that can settle the
    /// <c>CompilationStatus = Compiling</c> its dispatcher just flipped, so a leg that never
    /// completes strands the NodeType at Compiling for the life of the activation — and the
    /// (correct) single-flight status lock then ABSORBS every fresh trigger against it, so
    /// nothing recovers it short of re-activation.
    ///
    /// <para>The totality guard in <c>RunCompile</c> (<c>DefaultIfEmpty</c>) already makes an
    /// EMPTY completion terminal; this makes NO completion terminal. Together they close the
    /// contract "every dispatched compile reaches exactly one terminal status". The bound is
    /// NOT a retry, a watchdog or a supersede: it makes an IO/leaf answer, once, and the
    /// answer propagates through <c>RunCompile</c>'s <c>Catch</c> to a
    /// <c>CompilationStatus = Error</c> write naming the leg that hung.</para>
    ///
    /// <para>🚨 The timeout also CANCELS the leg: <see cref="CancellationDisposable"/> is
    /// disposed when the bound unsubscribes, tripping the token the leaf was started with, so
    /// an abandoned NuGet restore / Roslyn emit stops instead of pinning a compile thread for
    /// the life of the process. That is more than tidiness for the Roslyn leg — the per-node
    /// single-flight entry (<c>_inflightCompiles</c>) evicts only when its Task settles, so
    /// without cancellation every retry would receive the SAME hung Task and re-fail
    /// identically forever. A leg with nothing cancellable (assembly load + reflection: a
    /// running type initializer cannot be interrupted) simply IGNORES the token it is handed
    /// and the bound only settles the state machine — the honest limit of what it can do
    /// there, at the cost of one abandoned load thread.</para>
    /// </summary>
    private static IObservable<T> BoundLeg<T>(
        Func<CancellationToken, IObservable<T>> leg,
        TimeSpan bound,
        string legName,
        string nodePath)
        => Observable
            .Using(() => new CancellationDisposable(), cancel => leg(cancel.Token))
            .Timeout(bound, Observable.Throw<T>(new TimeoutException(
                $"Compile leg '{legName}' for '{nodePath}' did not complete within "
                + $"{bound.TotalSeconds:0}s. The compile fails terminally instead of parking at "
                + "CompilationStatus=Compiling forever (where the single-flight status lock would "
                + "absorb every later trigger); retry via the Compile button / a fresh "
                + "RequestedReleaseAt once the cause is understood.")));

    private JsonSerializerOptions JsonOptions => hub.JsonSerializerOptions;
    private readonly DynamicMeshNodeAttributeGenerator _attributeGenerator = new();

    // Per-nodeName single-flight: when two callers ask to compile the same
    // NodeType concurrently, the first one's Task runs the compile; every
    // other caller receives the SAME Task and awaits its result. No second
    // call to CompileAsyncCore (which the old SemaphoreSlim shape forced —
    // caller 2 waited for the semaphore, then re-entered the cache-check
    // path even though caller 1 had just finished). Entries clear once the
    // task settles so a future re-compile (e.g. after source edit) starts
    // fresh.
    private readonly ConcurrentDictionary<string, Lazy<InflightCompile>> _inflightCompiles =
        new(StringComparer.Ordinal);

    // One in-flight compile: its Task, and the lane moments its leader's bound times against.
    private sealed record InflightCompile(Task<CompileEmit> Task, CpuLaneWait LaneWait);

    /// <summary>
    /// Test seam (InternalsVisibleTo): runs on the emit's own thread with the compilation about to be
    /// emitted, so a test can pin that the production compile path reaches Roslyn on a dedicated
    /// thread with ConcurrentBuild off (Doc/Architecture/CompileOffTheThreadPool). Null in production.
    /// </summary>
    internal Action<CSharpCompilation>? OnEmitStarting { get; set; }

    // Query expansion lives in CodeQueryResolver (MeshWeaver.Compiler) so the NodeType
    // Configuration side menu can evaluate the *same* queries the compiler uses — the Sources /
    // Tests lists displayed in the UI are guaranteed to match the files compiled.
    //
    // The reference-set construction lives in CompileReferences (MeshWeaver.Compiler, #1707) —
    // which assemblies Roslyn can see is part of the compile input. This service only resolves
    // THIS mesh's installed-module composition from its service tree and threads it in. Lazy per
    // service instance: modules install at boot, before any compile runs.
    // 🚨 Keyed by the installed modules' MVIDs, not computed once: a module in its own load context
    // answers with its CURRENT generation (policy module-live-update-default), so after a live swap
    // the next compile must see the new generation's metadata — a once-per-service reference set is
    // the boot generation for the life of the process, and a NodeType written against the new
    // member would fail exactly as the 2026-10-05 incident did (CS0117). Unchanged module set ⇒ the
    // same instance, so the steady state costs one MVID read per module.
    private IReadOnlyList<MetadataReference> References => ReferenceSnapshot.References;

    /// <summary>
    /// The reference set AND the module files it was composed from, read from ONE enumeration of
    /// the installed modules. A compile takes this once and carries it to the emit, so the
    /// dependency-edge extraction tells modules apart by the very files Roslyn was handed — a live
    /// module swap (file N → N+1) during the compile cannot make the used module N look foreign.
    /// </summary>
    private ModuleReferenceSet ReferenceSnapshot
    {
        get
        {
            var modules = hub.ServiceProvider.GetServices<InstalledModuleAssembly>().ToArray();
            var key = string.Join(";", modules.Select(m => m.Mvid.ToString("N")).OrderBy(x => x, StringComparer.Ordinal));
            var cached = meshReferences;
            if (cached is not null && string.Equals(cached.Key, key, StringComparison.Ordinal))
                return cached;
            var composed = new ModuleReferenceSet(
                key, CompileReferences.ComposeWithModules(modules), [.. modules.Select(m => m.Assembly.Location)]);
            Interlocked.Exchange(ref meshReferences, composed);
            return composed;
        }
    }

    private ModuleReferenceSet? meshReferences;

    /// <param name="Key">The installed modules' MVIDs, sorted — what decides reuse.</param>
    /// <param name="References">The composed metadata references.</param>
    /// <param name="ModuleLocations">The installed module files those references were composed from.</param>
    private sealed record ModuleReferenceSet(
        string Key, IReadOnlyList<MetadataReference> References, ImmutableArray<string> ModuleLocations);

    /// <summary>
    /// Resolves every <c>@@</c> include via the toolchain's shaping
    /// (<see cref="NodeCompileShaping.ResolveCodeIncludes"/>), supplying the mesh-actor half:
    /// the System-impersonated, bounded include read (<see cref="ReadIncludeNode"/>).
    /// </summary>
    private IObservable<string> ResolveCodeIncludes(
        string code, HashSet<string> resolved, string? anchorPath, IDictionary<string, string>? closure = null)
        => NodeCompileShaping.ResolveCodeIncludes(
            code, resolved, anchorPath, ReadIncludeNode, logger, closure);

    /// <summary>
    /// 🚨 EVERY compile-path node read runs under the well-known System identity — the same rule
    /// (and the same <see cref="Observable.Using{TResult,TResource}(Func{TResource},Func{TResource,IObservable{TResult}})"/>
    /// shape) as <see cref="GetSourceCollection"/>. A compile reading the source it was asked to
    /// compile is framework infrastructure, NOT a user-scoped read, and the identity it would
    /// otherwise inherit is gone by the time the read is issued: every one of these reads is
    /// subscribed from a CONTINUATION of the source-snapshot chain, and the ambient
    /// <c>AccessService</c> context is an <c>AsyncLocal</c> that does not survive the hop onto
    /// whichever thread the upstream emitted on.
    ///
    /// <para>Without the scope the post is null-<c>AccessContext</c>, and the
    /// never-null PostPipeline guard REFUSES it (<c>d.Failed(reason)</c>, and
    /// <c>GetDataRequest</c> is not exempt). The single-argument <c>Failed</c> records no
    /// <c>ErrorType</c>, so <c>MeshNodeStreamExtensions.GetMeshNode</c> takes its
    /// non-<c>Unauthorized</c> branch and emits <b>null</b> — indistinguishable from "the node
    /// does not exist". For an <c>@@</c> include that means the directive is left VERBATIM in the
    /// source, Roslyn parses the <c>@@</c> line itself, and the NodeType parks at
    /// <c>CompileError</c> — which refuses portal readiness and holds every instance hub for the
    /// full 60s activation budget. Issue #1253 (memex-cloud 2026-08-12: 22 refused reads in one
    /// millisecond, the five <c>@@</c> targets of <c>FutuRe/LocalAnalysis/Source/ExternalDependencies</c>
    /// in file order).</para>
    ///
    /// <para>The scope must be established at SUBSCRIBE time and closed on that same flow.
    /// <c>RunAsSystem</c> covers the cold read and restores the caller on return and on every
    /// downstream notification. <c>Observable.Using</c> can dispose on the response thread and
    /// leave the subscriber elevated. Wrapping each read individually is deliberate: the include
    /// fallback starts from the FIRST read's emission, so it needs its own system scope.</para>
    ///
    /// <para>This is the explicit infrastructure opt-in AGENTS.md sanctions
    /// (<c>ImpersonateAsSystem</c>), NOT the "silently stamp hub-self as principal" fallback that
    /// was deleted 2026-05-21: the identity is chosen at a named callsite for a named reason, and
    /// the PostPipeline still fails closed for everything that does not opt in.</para>
    /// </summary>
    private IObservable<MeshNode?> ReadCompileSourceNode(
        string path, ReadTimeoutBehavior onTimeout)
    {
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        return accessService.RunAsSystem(
            () => hub.GetMeshNode(path, TimeSpan.FromSeconds(15), onTimeout));
    }

    /// <summary>
    /// Reads one include target — <paramref name="path"/> first, then
    /// <paramref name="fallbackPath"/> when it differs and the first read found the node genuinely
    /// ABSENT — and reports which path actually produced the node so nested includes anchor there.
    ///
    /// <para>🚨 The anchored read uses <see cref="ReadTimeoutBehavior.Throw"/>, not
    /// <c>EmitNull</c>, for one reason: only "absent" justifies spending a second 15s read, and
    /// <c>EmitNull</c> collapses a STALL into the same null — which would let one I/O stall cost
    /// 30s per include instead of 15s. The <see cref="TimeoutException"/> is caught here and
    /// degrades to exactly what <c>EmitNull</c> produced (an unresolved include, warned at the call
    /// site), so a stalled include still costs ONE read. The exception's diagnostics — elapsed
    /// time, the reading hub's in-flight snapshot — are logged rather than swallowed.</para>
    ///
    /// <para>Not a fault either way: this runs on the hub-ACTIVATION path, where turning a
    /// transient stall into a hard fault would park the type.</para>
    /// </summary>
    private IObservable<(MeshNode? Node, string Path)> ReadIncludeNode(
        string path, string? fallbackPath)
        => ReadCompileSourceNode(path, ReadTimeoutBehavior.Throw)
            .SelectMany(node => node is not null || fallbackPath is null
                ? Observable.Return<(MeshNode? Node, string Path)>((node, path))
                // Genuinely absent (no timeout) — the authored path is the other legal reading.
                : ReadCompileSourceNode(fallbackPath, ReadTimeoutBehavior.EmitNull)
                    .Select<MeshNode?, (MeshNode? Node, string Path)>(
                        fallback => (fallback, fallbackPath)))
            .Catch<(MeshNode? Node, string Path), TimeoutException>(ex =>
            {
                logger.LogWarning(ex,
                    "Code include @@{Path} STALLED (not absent) — the include stays unresolved and "
                    + "no fallback read is attempted, so one stall costs one read, not two", path);
                return Observable.Return<(MeshNode? Node, string Path)>((null, path));
            });

    /// <inheritdoc />
    public IObservable<string?> GetAssemblyLocation(MeshNode node)
        => AfterDependencyFloor(node.Path, "Compile", () => GetAssemblyLocationWithLog(node).Select(t => t.Path));

    /// <summary>
    /// 🚨 The compile half of the dependency-floor rule (#6195, see <see cref="INodeTypeDependencyFloor"/>):
    /// runs <paramref name="compile"/> only when this process meets the declared dependency floor
    /// of the package that owns <paramref name="nodePath"/>, and otherwise ends the attempt with
    /// <see cref="DependencyFloorUnmetException"/> BEFORE anything is read, emitted or loaded — so a
    /// replica running an older generation of a dependency can neither stamp a Roslyn verdict on
    /// the shared record nor load a build compiled against members it does not have. Both entries
    /// go through it: the compile (<see cref="CompileAndGetConfigurations"/>,
    /// <see cref="GetAssemblyLocation"/>) and the hydration of an existing build
    /// (<see cref="GetConfigurationsFromExistingAssembly"/>). No
    /// <see cref="INodeTypeDependencyFloor"/> registered (a mesh without a module host) means
    /// nothing is judged and the work runs as before.
    /// </summary>
    /// <param name="nodePath">The NodeType whose package floor is judged.</param>
    /// <param name="what">What is not run, for the log line: <c>Compile</c> or <c>Load</c>.</param>
    /// <param name="compile">The guarded work, built only once the floor is met.</param>
    private IObservable<T> AfterDependencyFloor<T>(string? nodePath, string what, Func<IObservable<T>> compile)
    {
        if (string.IsNullOrEmpty(nodePath)
            || hub.ServiceProvider.GetService<INodeTypeDependencyFloor>() is not { } floor)
            return Observable.Defer(compile);
        return floor.Unmet(nodePath)
            .Take(1)
            .DefaultIfEmpty(null)
            .SelectMany(unmet =>
            {
                if (unmet is null)
                    return compile();
                logger.LogWarning(
                    "{What} of {NodePath} NOT RUN on this replica — {Unmet}. No verdict is formed: the "
                    + "record is stamped Unavailable, not Error, and the last good build keeps its "
                    + "coordinates for the replicas that meet the floor (#6195).",
                    what, nodePath, unmet);
                return Observable.Throw<T>(new DependencyFloorUnmetException(nodePath, unmet));
            });
    }

    /// <summary>
    /// What one Roslyn emit produced: where the bytes landed, and the stage-1 CONTENT KEY digest
    /// of the fully generated input that produced them (#1707 slice 4 — see
    /// <see cref="GeneratedInputIdentity"/>).
    /// </summary>
    /// <param name="Path">Where the assembly landed.</param>
    /// <param name="InputDigest">The generated-input digest the cache key folds.</param>
    /// <param name="Warnings">Diagnostics the compile produced — carried up so they reach the
    /// compile ACTIVITY. The emit deliberately does not log them itself (the log-once contract),
    /// so this is how they travel to the one funnel that reports.</param>
    /// <param name="Edges">The forward dependency edges Roslyn read off this compile
    /// (<see cref="DependencyEdgeExtraction"/>), without build identity — the load stamps it.</param>
    private readonly record struct CompileEmit(
        string? Path, string? InputDigest, IReadOnlyList<string> Warnings, DependencyEdgeSet? Edges = null);

    /// <summary>
    /// One compile attempt's outcome: the assembly path (null on failure), the CONTENT KEY digest
    /// of the input that produced it, the <see cref="ActivityLog"/>, and — the point
    /// of carrying it — the ONE source snapshot the attempt was taken against. Every downstream
    /// stage (<see cref="DiscoverSourceVersionSnapshot"/>, <see cref="BuildFailureDiagnostics"/>)
    /// reuses <c>Sources</c> instead of re-discovering; see
    /// <see cref="GetAssemblyLocationWithLog"/>.
    ///
    /// <para>🚨 The digest is present on BOTH ways of reaching bytes (#3892): a fresh emit takes it
    /// three statements before Roslyn, and a disk-cache hit RESTORES the producing compile's own
    /// from beside the assembly (<see cref="GeneratedInputDigestFile"/>). It used to be null on the
    /// hit, which made the stamped dependency record — a PRODUCER artifact that ships inside
    /// bundles — carry the reserved <c>!input</c> guard or not depending on whether this machine's
    /// cache was warm. Null now means only "this attempt produced no assembly".</para>
    /// </summary>
    /// <summary>What the dependency-edge extraction needs beyond the compilation: the matched Code
    /// files with the text Roslyn saw for each, and the include closure.</summary>
    /// <param name="Roots">The matched Code files, in concatenation order.</param>
    /// <param name="Includes">The <c>@@</c> include closure: included path → its text.</param>
    private sealed record DependencyInputs(
        ImmutableArray<DependencySourceUnit> Roots,
        ImmutableSortedDictionary<string, string> Includes);

    private readonly record struct CompileAttempt(
        string? Path, string? InputDigest, ActivityLog Log, IReadOnlyList<MeshNode> Sources)
    {
        /// <summary>The forward dependency edges a FRESH emit read (null on a cache hit or a
        /// failure — no compilation ran here to read them from).</summary>
        public DependencyEdgeSet? Edges { get; init; }

        /// <summary>The fingerprint of the source these bytes were built from (#9409), or null when
        /// it is not established (<see cref="SourceFingerprintOfCompile"/>).</summary>
        public string? SourceFingerprint { get; init; }
    }

    /// <summary>
    /// Companion to <see cref="GetAssemblyLocation"/> that also surfaces the
    /// <see cref="ActivityLog"/> of the compile attempt — every executed source
    /// query, every matched Code path, the final compile result. The same chain
    /// runs underneath; this method is what <see cref="CompileAndGetConfigurations"/>
    /// uses so the response surfaced through <c>GetCompilationPathResponse.Log</c>
    /// reflects what actually happened (no double-compile to gather diagnostics).
    ///
    /// <para>🚨 ONE SOURCE SNAPSHOT PER COMPILE. The source set is discovered here, exactly
    /// once, and then THREADED — into the cache-key fold, into <see cref="CompileCore"/> (as
    /// its <c>sourcesOverride</c>), and out on <see cref="CompileAttempt.Sources"/> for the
    /// version-snapshot / failure-diagnostics stages. It used to be re-discovered
    /// independently at each of those stages: measured on a Monolith compile,
    /// <b>three</b> full source-set materializations per successful compile
    /// (<c>freshness</c> → <c>compile-core</c> → <c>version-snapshot</c>), each racing a fresh
    /// set of live <see cref="IMeshService.Query"/> discovery reads against the cached synced
    /// query. On memex those reads are cross-partition and measured ~0.25s each (issue #686),
    /// so the multiplication is paid in seconds against a mesh that a compile is already
    /// loading; on a fresh mesh it is ~0ms, which is precisely why the fresh-mesh comparison
    /// never showed it.</para>
    ///
    /// <para>It is also a CORRECTNESS fix, independent of cost: the three snapshots were three
    /// independent races over a LIVE source collection, so they could disagree. The cache key
    /// (<c>effectiveLastModified</c>) could be folded from set A while set B compiled and set C
    /// was recorded into <see cref="NodeTypeDefinition.CompiledSources"/> — and <c>CompiledSources</c>
    /// is what the recompile-needed check compares against, so a set that was never compiled
    /// either suppresses a needed recompile or triggers a spurious one. One snapshot cannot
    /// disagree with itself.</para>
    /// </summary>
    private IObservable<CompileAttempt> GetAssemblyLocationWithLog(
        MeshNode node, IReadOnlyList<MeshNode>? sourcesOverride = null)
    {
        var log = new ActivityLog(ActivityCategory.Compilation)
        {
            HubPath = node.Path,
            AffectedPaths = ImmutableList<string>.Empty.Add(node.Path)
        };

        if (string.IsNullOrEmpty(node.NodeType))
        {
            logger.LogDebug("Node {NodePath} has no NodeType, skipping assembly compilation", node.Path);
            return Observable.Return(new CompileAttempt(null, null,
                AppendInfo(log, $"Skipped — node '{node.Path}' has no NodeType.",
                        "activity.compile.skippedNoNodeType", ("path", node.Path))
                    .FinishByOutcome((int)hub.Version),
                Array.Empty<MeshNode>()));
        }

        var nodeName = cacheService.SanitizeNodeName(node.Path);
        // GetDllPath returns the flat shorthand ({cacheDir}/{nodeName}.dll) —
        // CompileToDiskAsync actually writes to a timestamped subdir.
        // TryGetLatestCachedDllPath resolves to the newest valid subdir DLL,
        // used below in the cache-hit branch so the load actually finds bytes.
        var dllPath = cacheService.GetDllPath(nodeName);

        // Resolve the owning NodeTypeDefinition once — used for source discovery
        // (Sources / Source convention) and for Configuration / ContentCollections.
        IObservable<NodeTypeDefinition?> resolveDef;
        string selfPath;
        if (node.Content is NodeTypeDefinition selfDef)
        {
            resolveDef = Observable.Return<NodeTypeDefinition?>(selfDef);
            selfPath = node.Path;
        }
        else
        {
            // ⚠️ EmitNull here is a DELIBERATE HOLD, not an endorsement. A stalled read of the
            // NodeType definition currently yields ntDef == null and the compile proceeds
            // against a null definition — a silently wrong compile. Making it throw is the
            // right end state, but this runs on the hub-ACTIVATION path where compile status
            // is cached: a transient stall would flip from "wrong compile" to "PARKED type"
            // (the UWDeepfield outage class), which needs its own retry/park semantics and its
            // own tests. Held at today's behaviour on purpose; the stall is no longer silent
            // (the read logs it at Warning with hub diagnostics). See the report.
            resolveDef = ReadCompileSourceNode(node.NodeType, ReadTimeoutBehavior.EmitNull)
                .Select(typeNode => typeNode.ContentAs<NodeTypeDefinition>(JsonOptions));
            selfPath = node.NodeType;
        }

        // ⏱️ Two clocks, because the 45s has to be SOMEWHERE and every guess so far picked the
        // wrong somewhere: one for resolving the NodeType definition (a bounded 15s read that
        // yields null on stall), one for the source snapshot that follows it. Both feed the
        // compile's ActivityLog so a single `get @{Type}/_Activity/compile-…` shows the split.
        var resolveClock = System.Diagnostics.Stopwatch.StartNew();
        return resolveDef.SelectMany(ntDef =>
        {
            var resolveMs = resolveClock.ElapsedMilliseconds;
            var snapshotClock = System.Diagnostics.Stopwatch.StartNew();
            // 🚨 THE compile's source snapshot — taken here, once, and reused by every stage
            // below (cache-key fold, CompileCore, and the caller's version-snapshot /
            // failure-diagnostics via CompileAttempt.Sources). See the method remarks.
            return SnapshotSources(ntDef, selfPath, sourcesOverride)
                .Select(nodes => nodes as IReadOnlyList<MeshNode> ?? nodes.ToList())
                .SelectMany(sources =>
                {
                    // Source-aware cache check: the LastModified of every source Code node +
                    // the NodeType itself. The cache is valid only if the compiled DLL is
                    // newer than the most recent source change — so the freshness fold and
                    // the compile MUST see the same set, which is why it is one snapshot.
                    var maxSourceLastModified = sources.Aggregate(
                        DateTimeOffset.MinValue,
                        (acc, n) => n.LastModified > acc ? n.LastModified : acc);
                    var snapshotMs = snapshotClock.ElapsedMilliseconds;
                    log = ntDef is null
                        ? AppendInfo(log,
                            $"⏱ NodeType definition resolved in {resolveMs}ms "
                            + "(NULL — the read stalled or the node is absent); "
                            + $"source snapshot {snapshotMs}ms "
                            + $"({sources.Count} node(s), taken ONCE and reused by every stage).",
                            "activity.compile.timingsUnresolved",
                            ("resolveMs", resolveMs), ("snapshotMs", snapshotMs), ("count", sources.Count))
                        : AppendInfo(log,
                            $"⏱ NodeType definition resolved in {resolveMs}ms (ok); "
                            + $"source snapshot {snapshotMs}ms "
                            + $"({sources.Count} node(s), taken ONCE and reused by every stage).",
                            "activity.compile.timings",
                            ("resolveMs", resolveMs), ("snapshotMs", snapshotMs), ("count", sources.Count));

                    var effectiveLastModified = node.LastModified > maxSourceLastModified
                        ? node.LastModified
                        : maxSourceLastModified;

                    IObservable<CompileAttempt> CompileSnapshot() =>
                        CompileCore(node, ntDef, selfPath, log, sources)
                            .Select(t => new CompileAttempt(t.Path, t.InputDigest, t.Log, sources)
                            {
                                Edges = t.Edges,
                                SourceFingerprint = t.SourceFingerprint,
                            });

                    if (cacheService.IsDiskCacheEnabled)
                    {
                        var cachedDllPath = cacheService.TryGetLatestCachedDllPath(nodeName, effectiveLastModified);
                        // 🚨 THE CONTENT KEY SURVIVES THE CACHE HIT (#3892). No compile runs here,
                        // so the digest is RESTORED from beside the bytes rather than recomputed:
                        // it is the digest of the compile that actually produced them, which is the
                        // only thing this path is entitled to claim (a recomputed one would fold
                        // THIS process's compiler and generator identities into a key describing
                        // someone else's emit). TryGetLatestCachedDllPath already refused an
                        // artifact without one, so a null here is a race — the directory went away
                        // under us — and falls through to a fresh compile, which is the right
                        // answer for bytes that are no longer there.
                        var cachedInputDigest = cachedDllPath is null
                            ? null
                            : GeneratedInputDigestFile.TryRead(cachedDllPath, logger);
                        if (cachedDllPath is not null && cachedInputDigest is not null)
                        {
                            // A source edit can land AFTER the producing snapshot but BEFORE its
                            // DLL finishes writing. A newer DLL timestamp therefore cannot prove
                            // that these sources were compiled. Compare the existing producing
                            // digest with this exact snapshot's generated input before reusing it;
                            // never stamp today's digest onto unverified earlier bytes.
                            return RegenerateCapturedInputDigest(node, ntDef, selfPath, sources)
                                .SelectMany(current =>
                                {
                                    if (!string.Equals(cachedInputDigest, current?.Digest, StringComparison.Ordinal))
                                        return CompileSnapshot();

                                    logger.LogDebug(
                                        "Using cached assembly for {NodePath} at {DllPath} (effectiveLastModified={EffectiveLastModified})",
                                        node.Path, cachedDllPath, effectiveLastModified);
                                    return Observable.Return(new CompileAttempt(
                                        cachedDllPath,
                                        cachedInputDigest,
                                        AppendInfo(log,
                                                $"Cache hit — returning {cachedDllPath} (effective LastModified={effectiveLastModified:O}).",
                                                "activity.compile.cacheHit",
                                                ("path", cachedDllPath),
                                                ("lastModified", effectiveLastModified.ToString("O")))
                                            .FinishByOutcome((int)hub.Version),
                                        sources)
                                    {
                                        // The digests are equal, so this snapshot generates exactly
                                        // the input the cached bytes came from (#9409).
                                        SourceFingerprint = current?.SourceFingerprint,
                                    });
                                });
                        }
                    }

                    // Hand the snapshot down as the override — CompileCore then short-circuits
                    // its own SnapshotSources to this authoritative point-in-time set.
                    return CompileSnapshot();
                });
        });
    }

    /// <summary>
    /// 🚨 The <paramref name="key"/> is REQUIRED, not optional, and that is the whole point (#3281).
    /// A compile's activity log is a RENDERED surface — the Tests / Overview areas and the compile
    /// runner all show it — so a sentence appended here without a catalog key persists as ENGLISH
    /// and no renderer can translate it afterwards (#3236). Making the parameter optional would let
    /// the next caller re-open the hole silently; the ratchet cannot see past a helper.
    ///
    /// <para>Text this platform does NOT compose — a Roslyn diagnostic, an upstream loader message —
    /// goes through <see cref="AppendVerbatimWarning"/>, which says so at the call site.</para>
    /// </summary>
    private static ActivityLog AppendInfo(
        ActivityLog log, string message, string key, params (string Name, object? Value)[] args)
        => log.Append(new LogMessage(message, LogLevel.Information).WithKey(key, args));

    /// <inheritdoc cref="AppendInfo"/>
    private static ActivityLog AppendWarning(
        ActivityLog log, string message, string key, params (string Name, object? Value)[] args)
        => log.Append(new LogMessage(message, LogLevel.Warning).WithKey(key, args));

    /// <inheritdoc cref="AppendInfo"/>
    private static ActivityLog AppendError(
        ActivityLog log, string message, string key, params (string Name, object? Value)[] args)
        => log.Append(new LogMessage(message, LogLevel.Error).WithKey(key, args));

    /// <summary>
    /// A warning whose text is VERBATIM UPSTREAM — a Roslyn diagnostic, formatted by the compiler
    /// with its own CS id, span and wording. No catalog can carry it (a template reduced to a lone
    /// <c>{detail}</c> is a translation of nothing), so it persists in English by design and the
    /// separate name is what keeps that a decision rather than an omission.
    /// </summary>
    private static ActivityLog AppendVerbatimWarning(ActivityLog log, string message)
        => log.Append(new LogMessage(message, LogLevel.Warning));

    /// <summary>
    /// Source-set discovery via the workspace SyncedQuery registry — one
    /// long-lived, cached, replayed <see cref="IObservable{T}"/> per
    /// <paramref name="selfPath"/>. The first call spins up a single
    /// <see cref="IMeshQueryCore.Query"/> per NodeType-resolved query
    /// (union of <c>Sources</c> + <c>Tests</c>); subsequent compiles for the
    /// same NodeType hit the registry's <c>Replay(1).RefCount()</c> cache and
    /// skip the Initial re-fetch entirely. Live updates flow through too —
    /// when a Source/Test Code node changes, the cached collection re-emits.
    /// </summary>
    private IObservable<IEnumerable<MeshNode>> GetSourceCollection(
        NodeTypeDefinition? ntDef, string selfPath)
    {
        // SHARED with the per-NodeType hub's sources/IsDirty watcher and any
        // layout-area that lists Source/Test children. Same cache id =
        // ONE Replay(1).RefCount() upstream subscription = "what the
        // compile sees" === "what the watcher computes IsDirty against".
        // If the cache keys diverged, IsDirty could disagree with whatever
        // bytes the compile produced (the bug class CodeEditRecompileTest
        // catches). See NodeSources.GetSources / NodeSources.CacheId.
        //
        // 🚨 Run the source GetQuery under System. Source-set discovery is
        // framework infrastructure, NOT a user-scoped read. Under a user-triggered
        // (or thread-hopped) compile the ambient identity can be lost, and the
        // per-source RLS check then routes a CheckPermission back INTO this hub —
        // a self-call that stalls the read until the ~45s sync-stream heartbeat
        // (the ~42s compile freeze; kickoff activity stuck Running at "Invoking
        // compiler…"). Observable.Using keeps the System scope alive for the live
        // GetQuery subscription. Mirrors InstallSourcesWatcher.
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        return Observable.Using(
            () => accessService?.ImpersonateAsSystem()
                  ?? System.Reactive.Disposables.Disposable.Empty,
            _ => NodeSources.GetSources(hub.GetWorkspace(), ntDef, selfPath));
    }

    /// <summary>
    /// Captures <c>{path → MeshNode.LastModified.Ticks}</c> for every source Code/Test
    /// node that feeds a compile of <paramref name="ntDef"/>. Used by the compile watcher
    /// to populate <c>NodeTypeDefinition.CompiledSources</c> on success so a future
    /// recompile-needed check is a data comparison (added/removed/modified)
    /// instead of a max-LastModified timing guess.
    /// <para>
    /// 🚨 On the compile path this is ALWAYS called with the snapshot the compile actually
    /// consumed (<see cref="CompileAttempt.Sources"/>), so it folds rather than re-discovers —
    /// that is what makes <c>CompiledSources</c> a record of what was compiled instead of a
    /// second, independently-raced observation of a live collection. A <c>null</c>
    /// <paramref name="sourcesOverride"/> (external callers) still takes its own snapshot.
    /// </para>
    /// <para>
    /// Uses <c>LastModified.Ticks</c> (not <c>Version</c>) because the framework's
    /// <c>UpdateNodeRequest</c> handler reliably refreshes <c>LastModified</c>, while
    /// <c>MeshNode.Version</c> is bumped only by the local workspace's
    /// <c>MeshNodeTypeSource</c> stamp and may not propagate through the synced
    /// mesh-level query that <c>HandleCreateRelease</c> reads from.
    /// </para>
    /// </summary>
    public IObservable<ImmutableDictionary<string, long>> DiscoverSourceVersionSnapshot(
        NodeTypeDefinition? ntDef, string selfPath,
        IReadOnlyList<MeshNode>? sourcesOverride = null) =>
        SnapshotSources(ntDef, selfPath, sourcesOverride)
            // One rule for both snapshots — see NodeTypeDefinition.SourceVersionOf.
            // A raw .LastModified.UtcTicks here records 1601 for any source with no
            // real timestamp, which compares equal across an edit and hides the
            // change from IsDirty forever (#1836). And the same carry the sources watcher
            // applies (SourceVersionCarry): a source whose CODE is unchanged keeps the
            // version of the generation the type already published, so a metadata-only
            // write (description, icon) is not recorded as a source change.
            .Select(nodes => SourceVersionCarry.Fold(
                nodes, ntDef?.CurrentSourceVersions, ntDef?.CurrentSourceDigests).Versions);

    /// <summary>
    /// Resolves the source set for a compile run. When the caller hands in a
    /// <paramref name="sourcesOverride"/> (the freshly-observed set from
    /// <c>HandleCreateRelease</c>'s uncached <c>IMeshService.Query</c>),
    /// use that — it's the authoritative post-update snapshot the trigger
    /// already evaluated. Otherwise fall back to the cached SyncedQuery.
    /// </summary>
    private IObservable<IEnumerable<MeshNode>> ResolveSources(
        NodeTypeDefinition? ntDef, string selfPath, IReadOnlyList<MeshNode>? sourcesOverride)
    {
        if (sourcesOverride is not null)
            return Observable.Return<IEnumerable<MeshNode>>(sourcesOverride);
        return GetSourceCollection(ntDef, selfPath);
    }

    /// <summary>
    /// 🚨 The ONE-SHOT source snapshot every compile stage reads — <see cref="ResolveSources"/>
    /// bounded to exactly one emission with a hard completion guarantee. The underlying
    /// <c>NodeSources.GetSources</c> synced query is a LIVE, never-completing collection; a bare
    /// <c>.Take(1)</c> on it means "wait for the first emission, potentially forever". When the
    /// query's Initial is genuinely lost (a subscription that raced a source-update burst — the
    /// memex-cloud 2026-07-20 Store/Plugin GitSync burst), that unbounded wait parked the compile
    /// at <c>CompilationStatus=Compiling</c> with NO error, NO terminal write and NO recovery
    /// path: the compile watcher needs a Pending TRANSITION, the release watcher gates on a
    /// SETTLED status, and the recovery kickoff is activation-one-shot — one hung snapshot wedged
    /// the NodeType absorbing-forever (every later trigger no-oped; only a recycle re-rolled the
    /// dice). Bounding the snapshot turns the lost Initial into a LOUD terminal failure: the
    /// timeout propagates through <c>RunCompile</c>'s Catch to a
    /// <c>CompilationStatus=Error</c> write naming the dead query, the park registry counts a
    /// bounded (non-deterministic) failure, and a fresh <c>RequestedReleaseAt</c> trigger — or
    /// the Compile button — retries cleanly. In every healthy state the snapshot is instant
    /// (Replay(1) cache) or one cold storage read, far below the bound.
    /// </summary>
    private IObservable<IEnumerable<MeshNode>> SnapshotSources(
        NodeTypeDefinition? ntDef, string selfPath, IReadOnlyList<MeshNode>? sourcesOverride)
        => SnapshotSourcesCore(ntDef, selfPath, sourcesOverride)
            .SelectMany(snapshot => snapshot.IsEstablished
                ? Observable.Return<IEnumerable<MeshNode>>(snapshot.Sources)
                // 🚨 NEVER COMPILE AGAINST AN UNESTABLISHED SOURCE SET. Handing Roslyn a set
                // that is short because a discovery query errored produces a completely
                // genuine-looking CS0246/CS0103 about the author's code — which the bake
                // readiness gate then cannot tell from a real image regression (issue #1218:
                // 14 of 56 sampled types on memex-cloud, all of which had compiled in ~1s the
                // same day on the same content). Fail with a DISTINGUISHABLE exception instead;
                // the terminal write-back records CompilationStatus.Unavailable, not Error.
                : Observable.Throw<IEnumerable<MeshNode>>(
                    new SourceDiscoveryUnavailableException(
                        $"Source discovery for '{selfPath}' could not be ESTABLISHED, so the compile "
                        + $"was not attempted: {snapshot.UnestablishedReason}. This is an availability "
                        + "failure, NOT a compile error — nothing is known to be wrong with the code, "
                        + "and compiling against the partial set would produce phantom diagnostics. "
                        + "Retry via the Compile button / a fresh RequestedReleaseAt once the mesh "
                        + "answers.")));

    /// <summary>
    /// The snapshot itself, WITH its establishment verdict. Split from
    /// <see cref="SnapshotSources"/> so the "empty because nothing matched" ⇄ "empty because the
    /// query never answered" distinction exists as data rather than being flattened into an
    /// indistinguishable empty list — see <see cref="SourceSnapshot"/>.
    /// </summary>
    private IObservable<SourceSnapshot> SnapshotSourcesCore(
        NodeTypeDefinition? ntDef, string selfPath, IReadOnlyList<MeshNode>? sourcesOverride)
    {
        var bound = _cacheOptions.SourceSnapshotTimeout;

        // 🚨 #6631 — every answer, from every leg and from a caller's override, is held against the
        // type's OWN source-version record: a set carrying an earlier version of a path the record
        // already names is a view behind the store, and is reported UNESTABLISHED (refused as "not
        // evaluated", never a verdict). In the race this is what lets the authoritative direct read
        // win over a cached synced query that missed an update — the cached leg replays
        // synchronously and used to win instantly, stale or not.
        var record = ntDef?.CurrentSourceVersions;

        // A caller-supplied override is a point-in-time snapshot — held to the same record.
        if (sourcesOverride is not null)
            return Observable.Return(SourceSetFreshness.RefuseIfOlderThanRecord(
                SourceSnapshot.Established(sourcesOverride), record));

        // 🚨 DIRECT READ FIRST — measured, not assumed.
        //
        // A compile needs a POINT-IN-TIME snapshot of its sources. It was taking that snapshot from
        // the cached SYNCED query (NodeSources.GetSources → workspace.GetQuery), which exists to
        // deliver LIVE updates — a guarantee a compile does not need and, on a large mesh, pays
        // dearly for. Measured on memex 2026-07-27/28, same box, same data:
        //
        //     the four discovery queries via IMeshService.Query   ~0.25s   (counts 16 / 4 / 1)
        //     the same discovery through the cached synced query   45.20s
        //
        // 45.20s is one SyncStreamOptions.HeartbeatInterval to within 200ms — the synced
        // subscription misses its Initial and idles until the periodic heartbeat re-delivers.
        // Everything else was ruled out by experiment first: the compile path itself is 0ms
        // discovery on a fresh mesh, with ONE silo and with TWO (so not topology), and the queries
        // themselves answer in a quarter second on memex (so not scale, ~90 schemas, or data
        // volume). See issue #686 for the full elimination.
        //
        // So read directly and keep the synced query only as a FALLBACK for the case the direct
        // read finds nothing — never the other way round. An earlier attempt (#682) kept the cache
        // primary and raced a DELAYED probe against it; the probe never fired once in production,
        // which is precisely the failure this ordering removes: the fast path is no longer
        // conditional on losing a race.
        //
        // 🚨 MERGE, not Concat — both start NOW and the first ANSWER wins.
        //
        // Concat is sequential: the synced query is not even subscribed until the probe has
        // COMPLETED, so every compile paid the probe's full latency up front — and the probe cannot
        // answer faster than SourceProbeQuietWindow, because each leg has to watch its chunked
        // Initial go quiet before it may emit. That is a floor of ~1s per compile that the previous
        // code never paid (the probe was DelaySubscription'd and, on a healthy mesh, never ran).
        // Measured on Hosting.Monolith.Test, same box, CompileLeafStabilityTest:
        //
        //     before #690 (cached primary)          4s
        //     #690 as merged (probe, then cached)  52s     ← 13×; pushed the suite past CI's 6m cap
        //     this change (true race)               ~4s
        //
        // Merging keeps #690's win intact — a STALLED synced query no longer costs 45s, because the
        // probe answers in about a read plus the quiet window — while a HEALTHY synced query answers
        // immediately and the probe's latency never lands on the critical path. Neither source is
        // privileged, so the fast path does not depend on winning a race: whichever is healthy
        // answers, and the loser is simply dropped by FirstAsync.
        //
        // The probe's `.Where(count > 0)` is what makes this safe to merge: a probe that finds
        // nothing stays SILENT and completes, so it can never beat the cached query with an empty
        // set (compiling against no sources is worse than the stall this exists to dodge). That
        // filter is also the likeliest reason #682's probe "never fired" — not the delay alone.
        return NodeCompileShaping.RaceSourceSnapshot(
                DirectSourceProbe(ntDef, selfPath, TimeSpan.Zero)
                    .Select(s => SourceSetFreshness.RefuseIfOlderThanRecord(s, record)),
                // 🚨 The cached leg's FAULT is unestablishment, not emptiness. A synced query
                // that errors used to propagate straight out of the snapshot as a raw exception
                // → terminal CompilationStatus.Error → a gating "regression" for a mesh read
                // that never happened. It now reports itself as unestablished, exactly like a
                // failed probe leg, and the race decides.
                Observable.Defer(() => ResolveSources(ntDef, selfPath, null).Take(1))
                    .Select(SourceSnapshot.Established)
                    .Select(s => SourceSetFreshness.RefuseIfOlderThanRecord(s, record))
                    .Catch((Exception ex) => Observable.Return(SourceSnapshot.Unavailable(
                        $"the synced source query '{NodeSources.CacheId(selfPath)}' faulted "
                        + $"({ex.GetType().Name}: {ex.Message})"))))
            .Timeout(bound)
            // A snapshot that never emits is the SAME condition as one whose queries errored:
            // the source set was not established. It reports as such (Unavailable, retryable)
            // rather than as a compile verdict — but it still SETTLES, so the NodeType can never
            // park at CompilationStatus=Compiling forever.
            .Catch<SourceSnapshot, TimeoutException>(_ => Observable.Return(
                SourceSnapshot.Unavailable(
                    $"no source set was produced within {bound.TotalSeconds:0}s — neither the direct "
                    + "mesh read nor the synced source query "
                    + $"('{NodeSources.CacheId(selfPath)}') answered")));
    }

    /// <summary>
    /// How long the cached synced source query gets before the uncached probe is even subscribed.
    /// Comfortably past a warm cache hit or one cold storage read, so the probe stays dormant in
    /// every healthy compile and only wakes for a genuinely stalled subscription.
    /// </summary>
    private static readonly TimeSpan SourceStallProbeDelay = TimeSpan.FromSeconds(3);

    /// <summary>How long the uncached probe waits for its chunked Initial to go quiet before
    /// treating the accumulated set as complete.</summary>
    private static readonly TimeSpan SourceProbeQuietWindow = TimeSpan.FromSeconds(1);

    /// <summary>One expanded source query's result — the nodes it matched, or the reason it did
    /// not answer. A failed leg is no longer interchangeable with an empty one (issue #1218).</summary>
    private readonly record struct SourceProbeLeg(
        string Query, IReadOnlyCollection<MeshNode> Nodes, string? Failure);

    /// <summary>
    /// The uncached escape hatch behind <see cref="SnapshotSources"/>: the SAME expanded source
    /// queries issued straight at <see cref="IMeshService"/>, bypassing the synced-query cache whose
    /// missed Initial is what idles until the 45s heartbeat. Subscription-delayed, so a healthy
    /// compile never issues it.
    ///
    /// <para>🚨 A FAILED leg no longer degrades to an empty one. It used to
    /// (<c>.Catch(_ =&gt; Return([]))</c>), which made the probe's answer silently PARTIAL whenever
    /// one of several queries errored — and the partial set then won the race and compiled, so a
    /// starved cross-partition read for a <c>shared=</c> source came out of Roslyn as
    /// <c>CS0246: The type or namespace name 'ScopeLibrary' could not be found</c>: a completely
    /// genuine-looking verdict about code that was fine (issue #1218, memex-cloud 2026-08-11). The
    /// leg now REPORTS its failure and the whole probe reports UNESTABLISHED, so the cached query
    /// still gets to answer — and if it cannot either, nothing is compiled.</para>
    /// </summary>
    private IObservable<SourceSnapshot> DirectSourceProbe(
        NodeTypeDefinition? ntDef, string selfPath, TimeSpan? subscriptionDelay = null)
    {
        var queries = CodeQueryResolver
            .ExpandAll(ntDef?.Sources, CodeQueryResolver.DefaultSources, selfPath)
            .Concat(CodeQueryResolver.ExpandAll(ntDef?.Tests, CodeQueryResolver.DefaultTests, selfPath))
            .ToArray();
        if (queries.Length == 0)
            return Observable.Empty<SourceSnapshot>();

        var mesh = hub.ServiceProvider.GetService<IMeshService>();
        if (mesh is null)
            return Observable.Empty<SourceSnapshot>();

        // 🚨 Run the probe under System, exactly as the CACHED leg already does
        // (GetSourceCollection). The two legs of RaceSourceSnapshot must observe the SAME source
        // set — a race whose competitors read under different identities is not a race, it is a
        // coin-flip between two different answers. This leg was the one still reading under
        // whatever ambient identity happened to survive: MeshService.Query stamps
        // request.UserId from AccessService at CALL time, and the call happens inside the Defer
        // below, i.e. at SUBSCRIBE — which DelaySubscription has already moved onto a ThreadPool
        // tick where the AsyncLocal is gone. The query then runs as Anonymous, and RLS answers
        // with the subset Anonymous may see. An empty answer is harmless (filtered by the
        // .Where below, so the cached leg decides), but a PARTIAL one — a cross-partition
        // `shared=` source the user can read and Anonymous cannot — is ESTABLISHED and NON-EMPTY,
        // so it WINS the race and Roslyn is handed a short set: the phantom
        // `CS0246: type or namespace 'X' could not be found` about code that is fine (issue
        // #1218). Reading as System makes the probe see what the cached leg sees.
        var accessService = hub.ServiceProvider.GetService<AccessService>();

        var probe = Observable
            .Defer(() => Observable
                .CombineLatest(queries.Select(q =>
                    // ACCUMULATE, never Take(1) on the raw stream: a query's Initial arrives in
                    // CHUNKS, so the first emission can be a partial set — and a partial source set
                    // compiles WRONG (missing files → phantom errors), which is worse than slow.
                    // Fold every change, then settle on a quiet window.
                    //
                    // 🚨 Defer per LEG — this lambda runs inside CombineLatest's SUBSCRIPTION, and
                    // the probe's subscription is SCHEDULED (DelaySubscription → a ThreadPool tick).
                    // When the mesh is disposed between scheduling and firing, mesh.Query →
                    // CaptureContext → GetService throws SYNCHRONOUSLY on the disposed DI container
                    // scope — and Rx routes a synchronous throw during a Producer's subscribe to
                    // the SUBSCRIBE CALLER, not to OnError, so neither this leg's .Catch nor the
                    // probe's outer .Catch ever sees it. The caller is the scheduler → unhandled on
                    // the ThreadPool → xUnit v3's AppDomain handler reports "[FATAL ERROR]
                    // ObjectDisposedException", waits for the run to finish, and Environment.Exit(2)s
                    // — the CI "exit=2 with an all-green trx" shard failures (first seen when #690
                    // made this probe run on every compile). Defer's FACTORY exceptions, by
                    // contrast, ARE forwarded to OnError — so the throw lands in this leg's .Catch
                    // below and the leg reports itself FAILED, exactly like any other faulted leg.
                    // 🚨 .AsSystem() — source-set discovery is framework infrastructure, not a
                    // user-scoped read (same reasoning as the cached SnapshotSources path, which
                    // wraps its GetQuery in ImpersonateAsSystem). The declaration has to ride on the
                    // REQUEST here rather than on an ambient scope, because the note above says this
                    // lambda runs inside a SCHEDULED subscription (DelaySubscription → a ThreadPool
                    // tick): an ambient impersonation scope established by the caller is long gone by
                    // then, so the read would resolve as Anonymous and return a silently PARTIAL
                    // source set — which is precisely the "compiles WRONG" failure this method warns
                    // about two comments up, and how a starved read surfaced as a completely
                    // genuine-looking CS0246 (#1218). See Doc/Architecture/QueryIdentity.
                    Observable.Defer(() => mesh.Query<MeshNode>(MeshQueryRequest.FromQuery(q).AsSystem()))
                        .Scan(ImmutableDictionary<string, MeshNode>.Empty, NodeCompileShaping.ApplyQueryChange)
                        .Throttle(SourceProbeQuietWindow)
                        .Take(1)
                        .Select(map => new SourceProbeLeg(
                            q, (IReadOnlyCollection<MeshNode>)map.Values.ToList(), null))
                        // 🚨 NAME the failure instead of erasing it. `.Catch(_ => empty)` made a
                        // dead query indistinguishable from an empty one, which is the whole
                        // defect: the surviving legs then produced a PARTIAL set that compiled.
                        .Catch((Exception ex) => Observable.Return(new SourceProbeLeg(
                            q, [], $"{ex.GetType().Name}: {ex.Message}")))))
                .Select(legs =>
                {
                    var failed = legs.Where(l => l.Failure is not null).ToList();
                    var merged = legs
                        .SelectMany(l => l.Nodes)
                        .Where(n => !string.IsNullOrEmpty(n.Path))
                        .GroupBy(n => n.Path)
                        .Select(g => g.First())
                        .ToList();

                    if (failed.Count > 0)
                    {
                        var reason = string.Join("; ", failed.Select(l => $"query '{l.Query}' → {l.Failure}"));
                        // Warning, not Debug: this is now a load-bearing diagnosis. It is the
                        // difference between "this NodeType is broken" and "this pod could not
                        // read the mesh", and an operator staring at a stalled rollout needs it.
                        logger.LogWarning(
                            "Source discovery for '{SelfPath}': {Failed} of {Total} source quer(ies) "
                            + "did NOT answer, so the source set is UNESTABLISHED and the compile will "
                            + "not run against the {Partial} node(s) the surviving queries returned. {Reason}",
                            selfPath, failed.Count, legs.Count, merged.Count, reason);
                        return SourceSnapshot.Unavailable(reason, merged);
                    }

                    logger.LogDebug(
                        "Source discovery for '{SelfPath}': direct mesh read returned {Count} source node(s).",
                        selfPath, merged.Count);
                    return SourceSnapshot.Established(merged);
                })
                // 🚨 NEVER win the race with an ESTABLISHED EMPTY set. A probe that legitimately
                // matched nothing must stay silent and let the cached query (and the outer
                // Timeout) decide — compiling against no sources when the cache holds them is
                // strictly worse than the stall this exists to dodge. An UNESTABLISHED report is
                // NOT filtered: RaceSourceSnapshot holds it back until both legs have answered,
                // so it never pre-empts a healthy set but is never lost either.
                .Where(s => !s.IsEstablished || s.Sources.Count > 0));

        return accessService
            // The scope INSIDE DelaySubscription, never around it: it is then entered on the
            // delayed subscribe — the very tick that calls mesh.Query and reads the ambient
            // identity — instead of on the composing thread whose AsyncLocal the hop discards.
            // Same ordering as GetSourceCollection.
            //
            // 🚨 RunAsSystem, never `Observable.Using(access.ImpersonateAsSystem, …)` (#1444/#1790).
            // Both enter the scope at Subscribe, which is the property this ordering needs; only
            // `Using` also defers the DISPOSE to whichever thread the probe terminates on, leaving
            // the subscriber latched as System. RunAsSystem keeps the entry and closes the exit.
            .RunAsSystem(
                () => probe)
            // A fault ESCAPING the per-leg catches (the whole CombineLatest, not one query) is
            // still unestablishment — the probe found out nothing.
            .Catch((Exception ex) => Observable.Return(SourceSnapshot.Unavailable(
                $"the direct source probe for '{selfPath}' faulted ({ex.GetType().Name}: {ex.Message})")))
            .DelaySubscription(subscriptionDelay ?? SourceStallProbeDelay);
    }

    /// <summary>
    /// IObservable end-to-end. Source discovery rides the cached SyncedQuery
    /// registered for this NodeType; @@ include resolution composes via
    /// <see cref="ResolveCodeIncludes"/>. The only Task→Observable bridge is
    /// the Roslyn <see cref="CompileAsync"/> call. No <c>Observable.FromAsync</c>,
    /// no <c>await</c> on hub round-trips — both are the canonical deadlock
    /// patterns documented in <c>Doc/Architecture/AsynchronousCalls.md</c>.
    /// </summary>
    private IObservable<(string? Path, string? InputDigest, ActivityLog Log, DependencyEdgeSet? Edges, string? SourceFingerprint)> CompileCore(
        MeshNode node, NodeTypeDefinition? ntDef, string selfPath, ActivityLog log,
        IReadOnlyList<MeshNode>? sourcesOverride = null)
    {
        var nodeName = cacheService.SanitizeNodeName(node.Path);
        var executedQueries = CodeQueryResolver
            .ExpandAll(ntDef?.Sources, CodeQueryResolver.DefaultSources, selfPath)
            .Concat(CodeQueryResolver.ExpandAll(ntDef?.Tests, CodeQueryResolver.DefaultTests, selfPath))
            .ToList();
        var matchedCodePaths = new List<string>();
        // The RAW node set the compile input below was shaped from — what the source fingerprint
        // is taken over (#9409).
        IReadOnlyList<MeshNode> compiledNodes = [];
        // The @@ include closure the substitution actually consumed (included path → its text),
        // collected BY the one include walk (NodeCompileShaping.ResolveCodeIncludes) — the
        // dependency-edge extraction attributes an included type to the INCLUDED node's owner.
        var includeClosure = new Dictionary<string, string>(StringComparer.Ordinal);

        // Source discovery: on the compile path this ALWAYS receives the snapshot
        // GetAssemblyLocationWithLog already took (one snapshot per compile — see its
        // remarks), so SnapshotSources short-circuits to it rather than racing a second
        // discovery. The override is also how HandleCreateRelease injects its uncached
        // IMeshService.Query snapshot — authoritative for the just-modified Code node.
        // Without an override, the .Take(1) on the cached observable could pick up the
        // pre-update Initial emission and the V2 compile would silently consume V1 source
        // — that was the V1↔V2 mismatch root cause in CodeEditRecompileTest.
        // ⏱️ PHASE TIMING. The 2026-07-27 outage was diagnosed — three times, wrongly — by inferring
        // WHERE a compile spends its time from the gaps between existing log lines. The activity log
        // showed 45.20s between "Invoking compiler…" and the source queries resolving, against 2.83s
        // of Roslyn, but nothing said WHY, so every fix attempted so far has been a guess at the
        // mechanism. This records the actual split into the compile's own ActivityLog, where it is
        // readable per compile (`get @{Type}/_Activity/compile-…`) instead of reconstructable only
        // by subtracting microsecond timestamps.
        var discoveryClock = System.Diagnostics.Stopwatch.StartNew();
        var discoverCodeFiles = SnapshotSources(ntDef, selfPath, sourcesOverride)
            .Select(matches =>
            {
                compiledNodes = matches as IReadOnlyList<MeshNode> ?? matches.ToList();
                // The dedup + executable filter + join order live in the toolchain
                // (NodeCompileShaping, #1707) — they shape the compile input.
                var (acc, matched) = NodeCompileShaping.CollectCompileSources(
                    compiledNodes, node.Path, logger);
                matchedCodePaths.AddRange(matched);
                logger.LogDebug(
                    "Source discovery for {NodePath}: matched {Count} Code nodes from {QueryCount} queries",
                    node.Path, matchedCodePaths.Count, executedQueries.Count);
                return acc;
            });

        return discoverCodeFiles
            // Stage: the cell-surface single-home gate (issue #1649 part 3) — refuses to
            // recompile another NodeType's `cellSurface: true` Source into THIS assembly.
            // Runs on the discovered snapshot (matchedCodePaths is populated by the Select
            // above), before any include resolution or Roslyn work is spent. The thrown
            // CompilationException propagates to RunCompile's terminal write-back
            // (CompilationStatus=Error, CompilationError = the naming message).
            .SelectMany(codeFiles =>
                ValidateCellSurfaceSingleHome(node.Path, selfPath, matchedCodePaths)
                    .Select(_ => codeFiles))
            .SelectMany(codeFiles => ResolveIncludesForCodeFiles(codeFiles, node.Path, includeClosure))
            // Stage: the source generators NodeTypes DECLARED for this compile (policy
            // declared-source-generators) — this type's own and those of every type whose sources
            // the snapshot pulls. Read before any Roslyn work, so a declared generator that cannot
            // be read fails the compile by name instead of compiling without it.
            // The include closure counts too: an `@@` include can pull a Code node out of ANOTHER
            // type's Source/ subtree, and that compile then carries the owner's sources.
            .SelectMany(codeFiles => ResolveDeclaredGenerators(selfPath, ntDef,
                    [.. matchedCodePaths, .. includeClosure.Keys])
                .Select(declaredGenerators => (codeFiles, declaredGenerators)))
            .SelectMany(stage =>
            {
                var (codeFiles, declaredGenerators) = stage;
                // Final stage: combine + compile. The Roslyn `Compile` call itself is
                // the only Task→Observable bridge in this whole method. The join order
                // lives in the toolchain (it shapes the emitted bytes).
                var codeFile = NodeCompileShaping.CombineSources(codeFiles);
                var sourceFingerprint = SourceFingerprintOfCompile(
                    compiledNodes, node.Path, codeFiles, includeClosure);
                var configuration = ntDef?.Configuration;
                var contentCollections = ntDef?.ContentCollections;

                // Snapshot the discovery into the activity log: every executed query +
                // every matched Code path. Lets the response carry "compile saw N
                // source files from queries [Q1, Q2…]" without re-running the pipeline.
                var discoveryMs = discoveryClock.ElapsedMilliseconds;
                var discoveryLog = sourcesOverride is not null
                    ? AppendInfo(log,
                        $"⏱ Source discovery took {discoveryMs}ms (reused source snapshot) — "
                        + "everything below this line is Roslyn.",
                        "activity.compile.discoveryReused", ("ms", discoveryMs))
                    : AppendInfo(log,
                        $"⏱ Source discovery took {discoveryMs}ms (synced query) — "
                        + "everything below this line is Roslyn.",
                        "activity.compile.discoveryQueried", ("ms", discoveryMs));
                foreach (var q in executedQueries)
                    // The query string is the mesh query LANGUAGE, not prose — it rides as written.
                    discoveryLog = AppendInfo(discoveryLog, $"Source query: {q}",
                        "activity.compile.sourceQuery", ("query", q));
                if (matchedCodePaths.Count == 0)
                {
                    discoveryLog = AppendWarning(discoveryLog,
                        $"Source discovery for '{node.Path}' matched 0 Code nodes — " +
                        "check that the Source Code nodes exist and the NodeType's " +
                        "`Sources` list points at them.",
                        "activity.compile.discoveryMatchedNone", ("path", node.Path));
                }
                else
                {
                    discoveryLog = AppendInfo(discoveryLog,
                        $"Source discovery matched {matchedCodePaths.Count} Code node(s): " +
                        string.Join(", ", matchedCodePaths),
                        "activity.compile.discoveryMatched",
                        ("count", matchedCodePaths.Count), ("paths", string.Join(", ", matchedCodePaths)));

                    // 🚨 …AND WHICH DECLARED QUERY MATCHED NOTHING (#3903). The line above is a
                    // count over the UNION, so a type that draws on a shared library reports a
                    // healthy-looking N while the query for its own Source subtree matched zero —
                    // and Roslyn, handed a set short of what the type declares, then emits
                    // completely genuine-looking CS0246/CS1061 about symbols nobody lost. That is
                    // the same phantom-diagnostic failure SourceSnapshot exists to prevent (#1218),
                    // reaching the compile through the one door it does not watch, and it is the
                    // reader — not the compiler — who pays: on memex.meshweaver.cloud the three
                    // unresolved names were hunted through module surfaces that never carried them.
                    // Warning, not Info: this is the diagnosis, and it belongs above the noise.
                    var unmatched = SourceCoverage.UnmatchedSourceQueries(
                        ntDef?.Sources, selfPath, matchedCodePaths);
                    if (unmatched is { Count: > 0 })
                    {
                        var declared = ntDef?.Sources is { Count: > 0 } s
                            ? s.Count
                            : CodeQueryResolver.DefaultSources.Count;
                        // The query strings are the mesh query LANGUAGE, not prose — they ride as
                        // written, exactly like activity.compile.sourceQuery above.
                        var queries = string.Join(", ", unmatched);
                        discoveryLog = AppendWarning(discoveryLog,
                            $"{unmatched.Count} of {declared} DECLARED source quer(ies) for "
                            + $"'{selfPath}' matched NO nodes: {queries}. The compile below runs "
                            + "against a source set SHORT of what this NodeType declares — an "
                            + "unresolved type or extension method is far more likely to be an "
                            + "absent source NODE than an absent module.",
                            "activity.compile.declaredQueryMatchedNone",
                            ("count", unmatched.Count), ("declared", declared),
                            ("path", selfPath), ("queries", queries));
                    }
                }

                // 🚨 Start the compile off-hub via Task.Run, never inline and never the IoPool — its IO
                // prefix may run on the pool, its CPU-bound Roslyn half does NOT: CompileAsyncCore hops
                // that onto a CompileThread (Doc/Architecture/CompileOffTheThreadPool).
                // For in-memory compilation CompileAsyncCore has NO await before the synchronous
                // Roslyn Emit (CompileToMemory), so CompileAsync() runs the ENTIRE compile
                // synchronously — the old `CompileAsync(...).ToObservable()` ran it on whatever
                // thread subscribed (the activity hub's action block), wedging the mesh; and
                // `_ioPool.Run` re-entered/parked on the Compile pool's SemaphoreSlim gate (idle
                // 40s wait). Task.Run (TaskScheduler.Default) has no gate and never captures the
                // calling scheduler — see OnThreadPool.
                //
                // 🚨 …and BOUND it. Everything inside CompileAsync — the NuGet restore for a
                // `#r "nuget:…"` (network IO with no timeout of its own), source generators,
                // Roslyn Emit, the disk write — had no wall clock around it, so a hung leaf
                // parked the type at Compiling for the life of the activation with nothing able
                // to recover it (the status lock correctly absorbs later triggers). The token
                // BoundLeg hands in is tripped when the bound fires, so NuGet/Roslyn actually
                // stop; the TimeoutException propagates (it is not a CompilationException, so the
                // Catch below leaves it alone) to RunCompile's terminal Error write.
                return CpuLaneBound.Bound(
                        (ct, laneWait) => OnThreadPool(() =>
                            CompileAsync(codeFile, configuration, contentCollections, node, declaredGenerators, laneWait, ct,
                                new DependencyInputs(
                                    [.. matchedCodePaths.Select((path, i) =>
                                        new DependencySourceUnit(path, codeFiles[i].Code ?? string.Empty))],
                                    includeClosure.ToImmutableSortedDictionary(StringComparer.Ordinal)))),
                        _cacheOptions.RoslynCompileTimeout, "roslyn-compile", node.Path,
                        _cpuLane is IoPool lanePool ? () => lanePool.AdmissionsCompleted : null,
                        laneState: _cpuLane is IoPool lane
                            ? () => new CpuLaneReading(lane.CurrentInFlight, lane.MaxConcurrency, lane.CurrentlyWaiting)
                            : null)
                    .Select(emit =>
                    {
                        var actualPath = emit.Path;
                        ActivityLog finalLog;
                        string? finalPath;
                        // 🚨 DIAGNOSTICS GO TO THE ACTIVITY. A compile's warnings belong on the
                        // record of that compile — the activity is what a reader opens, what the
                        // Tests/Overview areas render and what the runner streams, so a warning
                        // that only reached a server log reached nobody. Appended BEFORE the
                        // outcome line so the log reads in the order it happened; Warning severity
                        // never flips ActivityLog.Finish's terminal status, so surfacing them
                        // cannot turn a green compile red on its own.
                        discoveryLog = emit.Warnings.Aggregate(discoveryLog, AppendVerbatimWarning);
                        if (cacheService.IsDiskCacheEnabled)
                        {
                            if (actualPath != null && File.Exists(actualPath))
                            {
                                logger.LogDebug(
                                    "Compiled assembly for node {NodePath} at {DllPath}",
                                    node.Path, actualPath);
                                finalPath = actualPath;
                                finalLog = AppendInfo(discoveryLog,
                                    $"Compiled assembly written to {actualPath}.",
                                    "activity.compile.assemblyWritten", ("path", actualPath));
                            }
                            else
                            {
                                logger.LogWarning(
                                    "Assembly compilation succeeded but DLL not found at {DllPath}", actualPath);
                                finalPath = null;
                                finalLog = AppendError(discoveryLog,
                                    $"Compilation succeeded but DLL not found at {actualPath}.",
                                    "activity.compile.dllMissing", ("path", actualPath));
                            }
                        }
                        else
                        {
                            logger.LogDebug("Compiled assembly for node {NodePath} (in-memory)", node.Path);
                            finalPath = actualPath;
                            finalLog = AppendInfo(discoveryLog,
                                $"Compiled assembly loaded in-memory ({actualPath}).",
                                "activity.compile.assemblyInMemory", ("path", actualPath));
                        }
                        return (finalPath, emit.InputDigest,
                            finalLog.FinishByOutcome((int)hub.Version),
                            finalPath is null ? null : emit.Edges,
                            finalPath is null ? null : sourceFingerprint);
                    })
                    // 🚨 THE SINGLE REPORTER of a compile failure. Every CompilationException —
                    // Roslyn diagnostics from the disk emit (EmitCompilationToDirectory) or the
                    // in-memory emit (CompileToMemory), and the "could not be persisted" loss from
                    // EmitToDiskWithRetry — funnels here, and ONLY here is the exception logged.
                    // This is the only site that has all three of: the exception + its stack, the
                    // node path, and the source-discovery report. The emit sites used to log the
                    // same diagnostics too, which double-counted every failure in prod and put a
                    // context-free record first — do not re-add a log next to a `throw new
                    // CompilationException`.
                    .Catch<(string?, string?, ActivityLog, DependencyEdgeSet?, string?), CompilationException>(ex =>
                    {
                        var diag = CompileDiagnostics.BuildSourceDiscoveryReport(executedQueries, matchedCodePaths);
                        // 🚨 ORDER BY ACTIONABILITY — issue #1840. This report leads with the
                        // COMPILER'S VERDICT and carries a BOUNDED source-discovery sample after
                        // it. The old template put the (unbounded) discovery report first and left
                        // the diagnostics to the exception the console formatter prints afterwards
                        // — correct in a full pod log, useless in the incident ticket, because the
                        // red-log watcher keeps only LogWatcherOptions.MaxSampleLength (2000)
                        // characters of a burst. With 26 matched Code nodes the listing alone is
                        // ~2.4 kB, so the capture ended "…[truncated]" mid-listing and the CS ids
                        // never reached the ticket. Nothing was ever discarded — it was ordered
                        // out of the budget. See CompileDiagnostics.FormatCompileFailureReport.
                        //
                        // The exception is still attached: the full diagnostic set stays available
                        // in a complete pod log, and the parser reads the fault's own message off
                        // the exception line (which is what the incident fingerprint keys on, so
                        // this reordering cannot fork existing incidents).
                        //
                        // 🚨 …and the LEVEL is Warning (owner decision 2026-11-30): a failed
                        // compile is the source OWNER's — the package's repository or the space
                        // that authored it — never core's, and the type's CompilationStatus is the
                        // durable signal. The report names the owner (CurrentModuleVersion marks a
                        // package) and says so for a retired type (#5219).
                        CompileDiagnostics.ReportCompileFailure(
                            logger, ex, node.Path, ntDef?.PendingRetirement, ntDef?.CurrentModuleVersion,
                            executedQueries, matchedCodePaths);
                        // The ActivityLog is NOT size-capped, so it keeps the complete diagnostics
                        // AND the complete matched-node list — this is where the bounded sample
                        // above tells the reader to look.
                        var failedLog = AppendError(discoveryLog,
                                $"Compilation failed: {ex.Message}\n--- Source discovery ---\n{diag}",
                                // The LEAD is the platform's and translates; the Roslyn diagnostics
                                // and the discovery report ride verbatim as {detail} / {report}.
                                "activity.compile.failedWithDiscovery",
                                ("detail", ex.Message), ("report", diag))
                            .Finish((int)hub.Version, ActivityStatus.Failed);
                        return Observable.Return<(string?, string?, ActivityLog, DependencyEdgeSet?, string?)>(
                            (null, null, failedLog, null, null));
                    });
            });
    }

    /// <summary>
    /// 🚨 MeshWeaver#9409 — the <see cref="NodeTypeSourceFingerprint"/> of exactly the input a
    /// compile consumed: the snapshot it shaped and the <c>@@</c> closure its own substitution
    /// collected. It is the same value a bake records for the same source, so a registry that
    /// compiled a type itself can state what its bytes were built from.
    ///
    /// <para>Null (not established) for an empty input, whose hash measures nothing, and when a
    /// directive is still VERBATIM in the substituted text: that include did not resolve, the
    /// closure is short of it, and a stalled read looks the same as an absent node here. An
    /// unstated fingerprint is safe; a wrong one is not.</para>
    /// </summary>
    /// <param name="compiledNodes">The raw source node set the compile was shaped from.</param>
    /// <param name="nodeTypePath">The NodeType's path (diagnostics only).</param>
    /// <param name="resolvedFiles">The compile's files AFTER include substitution.</param>
    /// <param name="includeClosure">The include closure that substitution collected.</param>
    internal static string? SourceFingerprintOfCompile(
        IReadOnlyList<MeshNode> compiledNodes, string nodeTypePath,
        IReadOnlyList<CodeConfiguration> resolvedFiles, IReadOnlyDictionary<string, string> includeClosure)
    {
        if (resolvedFiles.Any(f => f.Code is { Length: > 0 } code
                                   && NodeCompileShaping.FindCodeIncludes(code).Count > 0))
            return null;
        var fingerprint = NodeTypeSourceFingerprint.Compute(compiledNodes, nodeTypePath, includeClosure);
        return string.Equals(fingerprint, NodeTypeSourceFingerprint.EmptySourceSet, StringComparison.Ordinal)
            ? null
            : fingerprint;
    }

    /// <summary>
    /// The cell-surface single-home gate (issue #1649 part 3): a NodeType whose resolved source
    /// set reaches into ANOTHER NodeType's <c>Source/</c>/<c>Test/</c> subtree (a <c>shared=</c>
    /// consumption) must not compile when that owner declares
    /// <see cref="NodeTypeDefinition.CellSurface"/> — <c>shared=</c> recompiles the owner's
    /// public types into this assembly, and with the owner's assembly on the kernel's cell
    /// surface every bare-name cell call would be ambiguous between the two copies
    /// (<c>CS0433</c>, observed live in Education#171). Failing the CONSUMER's compile with a
    /// message naming the owner prevents the duplicate copy from ever existing.
    ///
    /// <para>Zero-cost for the common case: a source set that never leaves <paramref name="selfPath"/>
    /// derives no foreign owners and performs no reads. Owner reads are bounded
    /// (<see cref="ReadTimeoutBehavior.EmitNull"/>) and degrade OPEN — a stalled/absent owner
    /// read cannot park an innocent consumer on a transient mesh stall; the persistent
    /// misconfiguration still fails deterministically on the next healthy compile.</para>
    /// </summary>
    private IObservable<Unit> ValidateCellSurfaceSingleHome(
        string nodePath, string selfPath, IReadOnlyList<string> sourcePaths)
    {
        var owners = NodeTypeDependencyGraph.ForeignSourceOwners(selfPath, sourcePaths);
        if (owners.IsEmpty)
            return Observable.Return(Unit.Default);

        return owners
            .Select(owner => ReadCompileSourceNode(owner, ReadTimeoutBehavior.EmitNull)
                .Take(1)
                .Select(ownerNode =>
                {
                    // EmitNull collapses "absent" and "stalled" into one null — deliberately, so
                    // a transient mesh blip can never turn into a hard compile failure here (the
                    // gate's fail-open direction, documented above). But the degradation must be
                    // LOUD: a null owner read skips exactly this owner's single-home validation,
                    // and if that owner really is cell-surface the CS0433 this gate exists to
                    // prevent surfaces later in cells — this line is what ties that back here.
                    if (ownerNode is null)
                    {
                        logger.LogWarning(
                            "Cell-surface single-home gate for '{SelfPath}': the owning NodeType "
                            + "'{Owner}' could not be read (absent or stalled) — skipping ITS "
                            + "single-home validation for this compile; if '{Owner}' declares "
                            + "cellSurface, re-compile once it is reachable",
                            selfPath, owner, owner);
                        return (Owner: owner, IsCellSurface: false);
                    }
                    return (Owner: owner,
                        IsCellSurface: ownerNode.ContentAs<NodeTypeDefinition>(JsonOptions)?.CellSurface == true);
                }))
            .MergeInline()
            .Where(t => t.IsCellSurface)
            .ToList()
            .SelectMany(violations =>
            {
                if (violations.Count == 0)
                    return Observable.Return(Unit.Default);
                var names = string.Join(", ", violations
                    .Select(v => $"'{v.Owner}'")
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
                return Observable.Throw<Unit>(new CompilationException(nodePath,
                    $"Cell-surface single-home violation: '{selfPath}' consumes Source/Test code owned by "
                    + $"cell-surface NodeType {names}. A `cellSurface: true` NodeType's source is "
                    + "single-home: a `shared=` consumer recompiles the same public types into a second "
                    + "assembly, making every bare-name kernel-cell call ambiguous (CS0433). Remove the "
                    + $"shared= source entry on '{selfPath}', or clear cellSurface on the owning type."));
            });
    }

    /// <summary>
    /// The source generators NodeTypes DECLARE for a compile of <paramref name="selfPath"/> (policy
    /// <c>declared-source-generators</c>, <see cref="DeclaredGenerators"/>): the type's own
    /// <c>generators</c>, and those of every type whose <c>Source/</c>/<c>Test/</c> subtree
    /// <paramref name="sourcePaths"/> (the matched sources AND the <c>@@</c> include closure) reaches
    /// into — the same owners, in the same order, the bake
    /// resolves (<see cref="DeclaredGenerators.CandidateOwners"/>).
    ///
    /// <para>🚨 It fails CLOSED, unlike the cell-surface gate above, because the two directions are
    /// opposite: skipping a generator compiles an assembly MISSING the code the declaration exists
    /// to generate, and that assembly would then be adopted and served. So a stalled read of a
    /// declaring owner or of one of its generator files is
    /// <see cref="SourceDiscoveryUnavailableException"/> (an availability failure, retried like any
    /// other unestablished source set), and a declared file that is genuinely absent is a
    /// <see cref="CompilationException"/> naming it. An owner that is ABSENT declares nothing.</para>
    ///
    /// <para>Zero-cost for a type that pulls no foreign sources and declares none: no read.</para>
    /// </summary>
    private IObservable<ImmutableArray<DeclaredGenerator>> ResolveDeclaredGenerators(
        string selfPath, NodeTypeDefinition? selfDefinition, IReadOnlyList<string> sourcePaths)
    {
        var owners = DeclaredGenerators.CandidateOwners(selfPath, sourcePaths);
        if (owners.Length == 1 && selfDefinition?.Generators is not { Count: > 0 })
            return Observable.Return(ImmutableArray<DeclaredGenerator>.Empty);

        return owners
            .Select(owner => (owner.Equals(selfPath, StringComparison.OrdinalIgnoreCase)
                    ? Observable.Return(selfDefinition)
                    : ReadDeclaredGeneratorNode(selfPath, owner)
                        .Select(n => n?.ContentAs<NodeTypeDefinition>(JsonOptions)))
                .SelectMany(definition => definition?.Generators is { Count: > 0 } entries
                    ? ReadDeclaredGenerator(selfPath, owner, entries).Select(g => (DeclaredGenerator?)g)
                    : Observable.Return<DeclaredGenerator?>(null)))
            // One owner after another, in CandidateOwners' order — the result is ordered either way,
            // and a sequential walk keeps the reads off the mesh in a burst.
            .Concat()
            .Where(generator => generator is not null)
            .Select(generator => generator!)
            .ToList()
            .Select(list => list.ToImmutableArray());
    }

    /// <summary>One owner's declared generator: every entry's Code node, read in declaration order.</summary>
    private IObservable<DeclaredGenerator> ReadDeclaredGenerator(
        string selfPath, string owner, IReadOnlyList<string> entries)
    {
        IObservable<ImmutableList<DeclaredGeneratorFile>> files = Observable.Return(ImmutableList<DeclaredGeneratorFile>.Empty);
        foreach (var entry in entries)
        {
            var path = DeclaredGenerators.FilePath(owner, entry);
            var declaredEntry = entry;
            files = files.SelectMany(acc => ReadDeclaredGeneratorNode(selfPath, path)
                .Select(node => node?.ContentAs<CodeConfiguration>(JsonOptions)?.Code is { Length: > 0 } code
                    ? acc.Add(new DeclaredGeneratorFile(path, code))
                    : throw new CompilationException(selfPath,
                        $"'{owner}' declares the source generator '{declaredEntry}', but no Code node with "
                        + $"source exists at '{path}'. '{selfPath}' pulls the sources of '{owner}', so it "
                        + "is compiled with that generator or not at all.")));
        }
        return files.Select(list => new DeclaredGenerator(owner, [.. list]));
    }

    /// <summary>
    /// A bounded System read of a declaring owner or a generator file. A stall is NOT "absent" here
    /// (see <see cref="ResolveDeclaredGenerators"/>): it surfaces as
    /// <see cref="SourceDiscoveryUnavailableException"/>, so the compile is retried rather than run
    /// without the generator.
    /// </summary>
    private IObservable<MeshNode?> ReadDeclaredGeneratorNode(string selfPath, string path)
        => ReadCompileSourceNode(path, ReadTimeoutBehavior.Throw)
            .Take(1)
            .Catch<MeshNode?, TimeoutException>(ex => Observable.Throw<MeshNode?>(
                new SourceDiscoveryUnavailableException(
                    $"The declared source generators for '{selfPath}' could not be ESTABLISHED: reading "
                    + $"'{path}' did not answer ({ex.Message}). The compile was not attempted, because "
                    + "compiling without a declared generator would emit an assembly missing the code it "
                    + "generates. Retry once the mesh answers.")));

    /// <summary>
    /// On a FAILED compile, re-derive the diagnostics in their structured, per-source-file
    /// form by assembling ONE LSP-style compilation (skeleton tree + one tree per src/test
    /// Code node, each carrying the MeshNode path as its <c>FilePath</c>) — exactly the model
    /// <see cref="SpeculativeCompilation"/> / <see cref="MeshNodeLanguageService"/> use, so a
    /// diagnostic's <see cref="Lsp.SourceLocation.SourcePath"/> is the Code node path. This is
    /// what lets the GUI mark each error at its exact line/column in a Monaco editor and link to
    /// the source. Runs only on failure (off the hub via <see cref="OnThreadPool{T}(Func{T})"/>),
    /// so the working success emit path is untouched. Reuses <see cref="GetCompilationInputsAsync"/>
    /// (already source-discovery-, @@-include- and NuGet-resolved).
    /// </summary>
    private IObservable<IReadOnlyList<Lsp.DiagnosticInfo>> BuildFailureDiagnostics(
        MeshNode node, IReadOnlyList<MeshNode>? sourcesOverride)
        => GetCompilationInputsAsync(node, sourcesOverride)
            .Take(1)
            .SelectMany(inputs => inputs is null
                ? Observable.Return<IReadOnlyList<Lsp.DiagnosticInfo>>(Array.Empty<Lsp.DiagnosticInfo>())
                // Pure Roslyn compute -> the bounded CPU lane, off the ThreadPool (CompileOffTheThreadPool).
                : _cpuLane.InvokeBlocking(ct => CompileDiagnostics.DiagnoseInputs(inputs, ct)))
            // 🚨 BOUNDED with the same clock as the emit leg — this runs on the FAILURE path,
            // where a hang is worst: the compile has already failed and this is what stands
            // between that failure and its terminal Error write. Unbounded, a stalled
            // re-compilation for diagnostics turned a plain Roslyn error into a Compiling wedge.
            // Expiry lands in the best-effort Catch below (empty diagnostics), so the real
            // failure still reports — with its flattened summary intact.
            .Timeout(_cacheOptions.RoslynCompileTimeout)
            // Diagnostics are best-effort GUI sugar — a failure here must never break the
            // compile result; the flattened FormatCompileFailure summary still surfaces.
            .Catch<IReadOnlyList<Lsp.DiagnosticInfo>, Exception>(ex =>
            {
                logger.LogDebug(ex, "Structured failure-diagnostics capture failed for {NodePath} (best-effort)", node.Path);
                return Observable.Return<IReadOnlyList<Lsp.DiagnosticInfo>>(Array.Empty<Lsp.DiagnosticInfo>());
            });

    /// <inheritdoc />
    public IObservable<NodeCompilationResult?> CompileAndGetConfigurations(
        MeshNode node,
        IReadOnlyList<MeshNode>? sourcesOverride = null)
        => AfterDependencyFloor(node.Path, "Compile", () => GetAssemblyLocationWithLog(node, sourcesOverride)).SelectMany(attempt =>
        {
            var (assemblyLocation, _, log, sources) = attempt;
            // The per-source version snapshot folds the SAME set the compile consumed
            // (attempt.Sources) — see GetAssemblyLocationWithLog: one snapshot per compile,
            // so CompiledSources records what was compiled instead of a second, independently
            // raced observation. Compose via SelectMany so the observable chain stays
            // reactive (no Task bridges, no .Result deadlocks).
            var ntDef = node.ContentAs<NodeTypeDefinition>(JsonOptions);
            var selfPath = ntDef != null ? node.Path : node.NodeType ?? node.Path;
            if (string.IsNullOrEmpty(assemblyLocation))
                // Failed compile: capture the per-source-file Roslyn diagnostics (one
                // LSP-style per-file-tree compilation of all this NodeType's src+test) so
                // the Settings → Progress error page can mark each error at its exact
                // position in a Monaco editor and link to the Code node. Failure-only — the
                // working success emit is untouched. The flattened summary still lives on
                // the ActivityLog (FormatCompileFailure).
                //
                // Diagnosed against the SNAPSHOT THAT FAILED, not a fresh discovery: a
                // re-read could return a different set and then report diagnostics for code
                // the failing compile never saw (and pay the discovery a second time).
                //
                // 🚨 #4280 — and the failure result CARRIES that snapshot as CompiledSources.
                // The terminal stamp compares the set Roslyn was handed against the node's
                // live set to tell "the code is wrong" from "the sources moved while it
                // compiled" (NodeTypeCompileParkRegistry.SourcesMovedSince); a failure result
                // that dropped the set it had in hand answered that question with null, so
                // the re-drive could never fire on the ordinary CS0246 path it exists for —
                // the exact failure Reinsurance#209 and Plugins#1823 showed (Copilot on
                // #4293). Same fold, same set, no second discovery: `sources` is the override,
                // so SnapshotSources returns it verbatim and reads nothing.
                return BuildFailureDiagnostics(node, sources)
                    .Zip(DiscoverSourceVersionSnapshot(ntDef, selfPath ?? "", sources),
                        (diags, consumed) => (NodeCompilationResult?)new NodeCompilationResult(
                            null, [], log, CompiledSources: consumed, Diagnostics: diags));

            return DiscoverSourceVersionSnapshot(ntDef, selfPath ?? "", sources)
                // 🚨 Assembly load + GetTypes() + MeshNodeProviderAttribute reflection +
                // config instantiation is heavy, synchronous, blocking work. Run it on the
                // ThreadPool (Task.Run), never inline (would wedge whatever hub action block
                // emitted upstream) and never the IoPool's gated blocking factory.
                //
                // 🚨 BOUNDED: this leg runs USER code (an attribute constructor, a type
                // initializer), so "it returns" is not a guarantee the framework can make —
                // one blocking static ctor used to pin the type at Compiling forever. Nothing
                // here is cancellable (a running type initializer cannot be interrupted), so
                // the bound settles the state machine with a terminal Error naming the leg and
                // the abandoned load thread is the honest cost.
                // The build's recorded package closure, armed BEFORE the load: a cache-hit attempt
                // (no emit in this process) never ran the emit's registration.
                .SelectMany(snapshot => BuildPackageProbing.ReadAndArm(
                        assemblyLocation, _fileSystemPool, cacheService, nugetResolver, _httpPool,
                        _cacheOptions.AssemblyLoadTimeout, logger)
                    .Select(_ => snapshot))
                .SelectMany(snapshot => BoundLeg(
                    _ => OnThreadPool(() =>
                        CompileResultFromAssembly(
                            node, assemblyLocation, log, snapshot, attempt.InputDigest,
                            // This IS the publish: assemblyLocation is the build of THIS source
                            // snapshot — just emitted, or a disk-cache hit whose producing digest
                            // matched it — so its context supersedes the older generations (#4013).
                            publishesTheBuild: true,
                            dependencyEdges: attempt.Edges)),
                    _cacheOptions.AssemblyLoadTimeout, "assembly-load", node.Path))
                // Re-Finish the log after CompileResultFromAssembly. CompileCore already
                // finished it, but CompileResultFromAssembly's downstream steps
                // (assembly load, MeshNodeProviderAttribute reflection) can append fresh
                // Error messages — those need to flip Status to Failed.
                // FinishByOutcome re-reads the log: an Error appended after the first
                // finish flips Status to Failed; warnings stay in the transcript without
                // demoting a green compile (the pin/fold split-brain fix — see
                // ActivityLog.FinishByOutcome).
                .Select(result => result is null
                    ? result
                    : result with
                    {
                        Log = result.Log?.FinishByOutcome((int)hub.Version),
                        SourceFingerprint = result.AssemblyLocation is null ? null : attempt.SourceFingerprint,
                    })
                .SelectMany(result => UploadToStoreIfNeeded(result, node));
        });

    /// <summary>
    /// After a successful Roslyn compile, push the bytes through <see cref="IAssemblyStore"/>
    /// so cross-silo readers can hydrate the same compile output without recompiling.
    /// Stamps the returned <see cref="AssemblyStoreLocation"/> onto a new
    /// <see cref="NodeCompilationResult"/>; the watcher then denormalises Collection +
    /// ContentPath onto <c>NodeTypeDefinition.LatestAssembly{Collection,Path}</c>.
    /// <para>
    /// Upload failures don't fail the compile — the local assembly is still usable in
    /// the producing silo, only cross-silo activation needs the store. We log and pass
    /// the un-stamped result through so the compile completes and a fresh Release
    /// MeshNode still gets written.
    /// </para>
    /// <para>
    /// Memory-mode compiles (<c>memory://...</c>) skip the upload — there are no bytes
    /// on disk to read, and the in-memory ALC the cache service holds is per-process by
    /// design. Memory mode is reserved for unit-test fast paths; production silos run
    /// disk-cache mode where this upload always happens.
    /// </para>
    /// </summary>
    private IObservable<NodeCompilationResult?> UploadToStoreIfNeeded(NodeCompilationResult? result, MeshNode node)
    {
        if (result is null
            || string.IsNullOrEmpty(result.AssemblyLocation)
            || result.AssemblyLocation.StartsWith("memory://", StringComparison.Ordinal))
            return Observable.Return(result);
        if (result.NodeTypeConfigurations.Count == 0)
            return Observable.Return(result);
        if (_assemblyStore is NullAssemblyStore)
        {
            // A null store is a misconfiguration in any non-trivial host. Log once
            // per compile so the operator notices — silent skip strands cross-silo
            // activation with Status=Ok + null assembly fields.
            logger.LogWarning(
                "Compile for {NodePath} produced an assembly but IAssemblyStore is NullAssemblyStore — " +
                "downstream cross-silo activation will see Status=Ok with null LatestAssembly fields. " +
                "Register a real IAssemblyStore (AddBlobAssemblyStore / AddFileSystemAssemblyStore).",
                node.Path);
            return Observable.Return(result);
        }

        byte[] dll;
        byte[]? pdb = null;
        try
        {
            dll = File.ReadAllBytes(result.AssemblyLocation);
            var pdbPath = Path.ChangeExtension(result.AssemblyLocation, ".pdb");
            if (File.Exists(pdbPath))
                pdb = File.ReadAllBytes(pdbPath);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "AssemblyStore upload skipped for {NodePath}: could not read bytes from {Path}",
                node.Path, result.AssemblyLocation);
            return Observable.Return(result);
        }

        var version = node.Version > 0 ? node.Version : 1;
        var uploadBound = _cacheOptions.AssemblyStoreUploadTimeout;
        return _assemblyStore.PutWithLocation(node.Path, version, dll, pdb)
            .Select(loc => (NodeCompilationResult?)(result with
            {
                Collection = string.IsNullOrEmpty(loc.Collection) ? null : loc.Collection,
                ContentPath = string.IsNullOrEmpty(loc.ContentPath) ? null : loc.ContentPath,
                Version = version
            }))
            // 🚨 BOUNDED — the last unbounded leg of the compile pipeline. A wedged blob
            // endpoint (no timeout of its own) left the compile hanging AFTER a perfectly good
            // Roslyn emit, so the NodeType sat at Compiling forever with the assembly already
            // on disk. Expiry is deliberately NOT terminal-Error: an upload failure has never
            // failed a compile (see the summary above), and a bound must not silently change
            // that contract — the TimeoutException falls into the same Catch as any other
            // upload fault, which logs, records the leg on the ActivityLog and passes the
            // un-stamped result through. The compile SETTLES (Ok, with a loud warning about
            // cross-silo activation) instead of hanging.
            .Timeout(uploadBound)
            .Catch<NodeCompilationResult?, Exception>(ex =>
            {
                // 🚨 THE BYTES DID NOT LAND ⇒ THE COMPILE FAILED (memex, 2026-09-08). An IOException
                // out of the store — and ShortWriteException in particular — says the file the
                // record would name is not there, or not whole. The "settles Ok with a warning"
                // contract below was written for a blob endpoint that was UNREACHABLE while the
                // local emit still served this silo; it is the wrong answer for a store that
                // ACCEPTED the write and kept 3 MiB of it. With /data full, that contract minted
                // three Release nodes in two minutes for three DLLs the same pod could not load,
                // and each corrupt-delete cycle triggered the next compile. So this class of
                // fault is TERMINAL: it propagates as the compile's error, ApplyCompileFailure
                // writes Error with the disk numbers, TryCreateReleaseNode is skipped, and the
                // previous build's coordinates stay in place. The park registry then bounds the
                // retries (it is a non-deterministic infra fault), so a volume freed within the
                // bound self-heals and one that is not parks the type with the reason on it.
                if (ex is IOException storeFault)
                {
                    logger.LogError(storeFault,
                        "AssemblyStore REFUSED the publication for {NodePath}@v{Version}: the compiled "
                        + "bytes did not land, so the compile is FAILED and no Release is minted",
                        node.Path, version);
                    return Observable.Throw<NodeCompilationResult?>(
                        new AssemblyPublicationException(node.Path, version, storeFault, result.Log));
                }

                logger.LogWarning(ex,
                    "AssemblyStore upload failed for {NodePath}@v{Version}; compile still succeeded locally",
                    node.Path, version);
                var reason = ex is TimeoutException
                    ? $"did not complete within {uploadBound.TotalSeconds:0}s"
                    : $"failed — {ex.Message}";
                // Surface it where compile diagnosis actually looks: the activity log the
                // terminal write copies from. A silent Ok whose LatestAssembly* fields are null
                // is how cross-silo activation breaks with no trace.
                var log = result.Log;
                if (log is null)
                    return Observable.Return(result);
                return Observable.Return<NodeCompilationResult?>(result with
                {
                    // 🚨 Two keys, not one with a {reason} argument: `reason` is a CLAUSE this
                    // platform composes, so splicing it into a translated sentence would hand a
                    // German reader half a German line. Each branch is a whole sentence instead.
                    Log = ex is TimeoutException
                        ? AppendWarning(log,
                            $"Compile leg 'assembly-store-upload' for '{node.Path}'@v{version} {reason}. "
                            + "The compile SUCCEEDED locally and settles Ok, but the assembly was not "
                            + "published to the store — cross-silo activation of this NodeType will not "
                            + "find it until a later compile uploads successfully.",
                            "activity.compile.storeUploadTimedOut",
                            ("path", node.Path), ("version", version),
                            ("seconds", uploadBound.TotalSeconds.ToString("0")))
                        : AppendWarning(log,
                            $"Compile leg 'assembly-store-upload' for '{node.Path}'@v{version} {reason}. "
                            + "The compile SUCCEEDED locally and settles Ok, but the assembly was not "
                            + "published to the store — cross-silo activation of this NodeType will not "
                            + "find it until a later compile uploads successfully.",
                            "activity.compile.storeUploadFailed",
                            ("path", node.Path), ("version", version), ("detail", ex.Message))
                });
            });
    }

    /// <inheritdoc />
    public IObservable<NodeCompilationResult?> GetConfigurationsFromExistingAssembly(string localPath, string nodeTypePath)
    {
        if (string.IsNullOrEmpty(localPath))
            return Observable.Return((NodeCompilationResult?)null);

        // 🚨 The build's recorded package closure (#r "nuget:") is resolved and its probing
        // directories registered for THIS path before anything is loaded — this shortcut is how a
        // replica that never compiled the type, and every process after a restart, reads a build
        // (BuildPackageProbing). A build with no recorded package keeps the eager contract callers
        // rely on: the work happens when CALLED, inside the caller's pool slot. One that has to wait
        // for the resolution loads on the file-system lane once it answers.
        //
        // 🚨 #6195 — a build is LOADED only on a replica that meets its package's dependency floor,
        // exactly as it is COMPILED only there: hydration is how an older replica would otherwise
        // load a newer build whose dependency members it lacks, and the contract handler stamps the
        // resulting reflection failure as Error on the shared record. With a floor registered the
        // load waits for its answer and then runs on the file-system lane, never on the thread
        // that answered; with none, the eager in-the-caller's-slot contract below is unchanged.
        var recorded = BuildPackageProbing.RecordedReferences(localPath);
        if (string.IsNullOrEmpty(nodeTypePath)
            || hub.ServiceProvider.GetService<INodeTypeDependencyFloor>() is null)
            return LoadExisting(localPath, nodeTypePath, recorded, eager: true);
        return AfterDependencyFloor(nodeTypePath, "Load", () => LoadExisting(localPath, nodeTypePath, recorded, eager: false));
    }

    /// <summary>
    /// The hydration load itself: the recorded package closure's probing armed first when there is
    /// one, then one assembly load and the reflection read of its configurations. <paramref name="eager"/>
    /// keeps the historical contract for a build with no recorded package — the load happens when
    /// CALLED, inside the caller's pool slot; otherwise it runs on the file-system lane.
    /// </summary>
    private IObservable<NodeCompilationResult?> LoadExisting(
        string localPath, string nodeTypePath, IReadOnlyList<NuGetPackageReference> recorded, bool eager)
    {
        if (recorded.Count == 0)
            return eager
                ? Observable.Return(LoadExistingAssembly(localPath, nodeTypePath))
                // atomic-blocking-leaf: one assembly load and the reflection read of its configurations
                : _fileSystemPool.InvokeBlocking(_ => LoadExistingAssembly(localPath, nodeTypePath));
        return ArmPackageProbing(localPath, recorded)
            // atomic-blocking-leaf: one assembly load and the reflection read of its configurations
            .SelectMany(_ => _fileSystemPool.InvokeBlocking(_ => LoadExistingAssembly(localPath, nodeTypePath)));
    }

    private NodeCompilationResult? LoadExistingAssembly(string localPath, string nodeTypePath)
    {
        // Synthesise a minimal MeshNode for CompileResultFromAssembly's ALC bookkeeping.
        // The Path is what determines the cache key — the rest of the node is irrelevant
        // for this path because we're not running Roslyn.
        var stubNode = new MeshNode(MeshNode.FromPath(nodeTypePath).Id, MeshNode.FromPath(nodeTypePath).Namespace);
        var log = new ActivityLog(ActivityCategory.Compilation) { HubPath = nodeTypePath };
        var result = CompileResultFromAssembly(stubNode, localPath, log,
            ImmutableDictionary<string, long>.Empty);
        // CompileResultFromAssembly hands back a log that's still Running (the
        // constructor default). Finish it so callers (response.Log readers,
        // activity-MeshNode renderers) see a terminal Succeeded / Failed.
        // ActivityLog.Finish reads its own Messages: any Error appended along
        // the way (assembly load fail, reflection fail) flips status to Failed
        // automatically — we pass Succeeded as the floor, the message-level
        // dominates a higher severity. CompileCore on the fresh-compile path
        // already Finishes; this branch covers the assembly-hydration shortcut.
        if (result is not null)
        {
            result = result with
            {
                Log = (result.Log ?? log).FinishByOutcome((int)hub.Version)
            };
        }
        return result;
    }

    /// <summary>
    /// Reactive: emits the assembled <see cref="CompilationInputs"/> for the NodeType — every
    /// source as its own paired <c>(Path, Code)</c> entry, the @@-include resolution applied,
    /// NuGet refs resolved, the skeleton (assembly attribute + generated provider class)
    /// generated separately. Callers build their own <c>CSharpCompilation</c> or
    /// <c>AdhocWorkspace</c> from these inputs — per-file syntax trees mean positions in
    /// language-service queries map back to what the user is editing in Monaco.
    /// <para>
    /// Distinct from the emit path (<see cref="CompileCore"/>) which concatenates all sources
    /// into one syntax tree to produce an assembly. Used by <c>MeshNodeLanguageService</c>
    /// (hover / completion / diagnostics) and <c>SpeculativeCompilation</c> (the /code pre-flight
    /// check). Does NOT register NuGet probing directories — that's emit-path bookkeeping.
    /// </para>
    /// </summary>
    public IObservable<CompilationInputs?> GetCompilationInputsAsync(
        MeshNode node,
        IReadOnlyList<MeshNode>? sourcesOverride = null)
    {
        if (string.IsNullOrEmpty(node.NodeType))
            return Observable.Return<CompilationInputs?>(null);

        NodeTypeDefinition? selfDef = node.ContentAs<NodeTypeDefinition>(JsonOptions);
        IObservable<NodeTypeDefinition?> resolveDef = selfDef != null
            ? Observable.Return<NodeTypeDefinition?>(selfDef)
            // EmitNull — same deliberate hold as GetCompilationInputs above (activation path).
            : ReadCompileSourceNode(node.NodeType, ReadTimeoutBehavior.EmitNull)
                .Select(typeNode => typeNode.ContentAs<NodeTypeDefinition>(JsonOptions));
        string selfPath = selfDef != null ? node.Path : node.NodeType;

        return resolveDef.SelectMany(ntDef =>
            SnapshotSources(ntDef, selfPath, sourcesOverride)
                .SelectMany(matches =>
                {
                    var pairs = NodeCompileShaping.CollectSourcePairs(matches);
                    return ResolveIncludesForPairs(pairs)
                        .SelectMany(resolvedPairs =>
                            // Reactive input assembly — NOT in the pool (see
                            // AssembleCompilationInputs). Only the Roslyn Emit border
                            // touches the pool.
                            AssembleCompilationInputs(node, ntDef, resolvedPairs));
                }));
    }

    /// <summary>Resolves @@ includes for each source independently, preserving paths. Sequential aggregation matches <see cref="CompileCore"/>.</summary>
    private IObservable<List<(string Path, CodeConfiguration Config, long LastModifiedTicks)>>
        ResolveIncludesForPairs(IReadOnlyList<(string Path, CodeConfiguration Config, long LastModifiedTicks)> pairs)
    {
        if (pairs.Count == 0)
            return Observable.Return(new List<(string, CodeConfiguration, long)>());

        IObservable<List<(string, CodeConfiguration, long)>> chain =
            Observable.Return(new List<(string, CodeConfiguration, long)>(pairs.Count));
        foreach (var p in pairs)
        {
            var pair = p;
            chain = chain.SelectMany(acc =>
                ResolveCodeIncludes(pair.Config.Code!, new HashSet<string>(), pair.Path)
                    .Select(resolvedCode =>
                    {
                        var resolvedConfig = !ReferenceEquals(resolvedCode, pair.Config.Code)
                            ? pair.Config with { Code = resolvedCode }
                            : pair.Config;
                        acc.Add((pair.Path, resolvedConfig, pair.LastModifiedTicks));
                        return acc;
                    }));
        }
        return chain;
    }

    private IObservable<CompilationInputs?> AssembleCompilationInputs(
        MeshNode node,
        NodeTypeDefinition? ntDef,
        IReadOnlyList<(string Path, CodeConfiguration Config, long LastModifiedTicks)> resolvedPairs)
    {
        var nodeName = cacheService.SanitizeNodeName(node.Path);

        // Skeleton: assembly attribute + generated provider class. Passing codeFile=null
        // suppresses user-code emission so the skeleton stays decoupled from user sources.
        var rawSkeleton = _attributeGenerator.GenerateAttributeSource(
            node, codeFile: null, ntDef?.Configuration, ntDef?.ContentCollections);
        var (skeleton, skeletonNugetRefs) = NuGetDirectiveParser.Extract(rawSkeleton);

        // User #r "nuget:..." directives can sit in any source file. Aggregate across files
        // so cross-file references resolve. (Skeleton-derived nugetRefs is normally empty —
        // the generator doesn't emit #r — but handle them for forward-compatibility.)
        var allNugetRefs = new List<NuGetPackageReference>(skeletonNugetRefs);
        var strippedSources = new List<(string Path, string Code, long LastModifiedTicks)>(resolvedPairs.Count);
        var sourceNugetRefs = ImmutableDictionary.CreateBuilder<string, ImmutableArray<NuGetPackageReference>>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var p in resolvedPairs)
        {
            var (stripped, refs) = NuGetDirectiveParser.Extract(p.Config.Code ?? string.Empty);
            allNugetRefs.AddRange(refs);
            if (refs.Length > 0)
                sourceNugetRefs[p.Path] = [.. refs];
            strippedSources.Add((p.Path, stripped, p.LastModifiedTicks));
        }

        // 🚨 100% reactive — NO await, and the input assembly is NOT wrapped in
        // _ioPool.Run. The only async leaf is NuGet restore (network IO), and it runs
        // ONLY when a `#r "nuget:"` directive is present — bridged through the IoPool
        // reactively. The common case (no NuGet) is a pure Observable.Return, so the
        // pipeline stays reactive end-to-end and never blocks/parks: only Roslyn's
        // synchronous Emit touches the pool (see CompileCore → OnThreadPool/InvokeBlocking).
        IObservable<ImmutableArray<MetadataReference>> referencesObs =
            allNugetRefs.Count > 0
                ? nugetResolver.Resolve(allNugetRefs)
                    // One assembly per name (CompileReferences.WithPackageAssemblies) — the same
                    // composition as the emit path, so diagnostics agree with the compile. It READS
                    // the assembly files (AssemblyName.GetAssemblyName), and a warm resolution replays
                    // on the subscriber's thread, so the composition is its own blocking leaf on the
                    // file-system lane — taken only AFTER the resolution emits, so no slot is held
                    // while waiting for it.
                    // One reference per package assembly, each a file read: the token is checked
                    // before every path, so a drain ends the composition between files.
                    .SelectMany(resolved => _fileSystemPool.InvokeBlocking(ct => CompileReferences
                        .WithPackageAssemblies(References, CheckingEach(resolved.AssemblyPaths, ct))
                        .ToImmutableArray()))
                : Observable.Return(References.ToImmutableArray());

        return referencesObs.Select(references =>
        {
            var parseOptions = EmitPipeline.CreateParseOptions();
            // Run options (ConcurrentBuild off): these inputs drive the diagnostics / language-service
            // compilations, which must not fan out onto the shared ThreadPool either.
            var compilationOptions = EmitPipeline.CreateRunCompilationOptions();

            var sourcesArray = strippedSources
                .Select(s => (s.Path, s.Code))
                .ToImmutableArray();

            var versions = ImmutableDictionary<string, long>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase);
            foreach (var s in strippedSources)
                versions = versions.SetItem(s.Path, s.LastModifiedTicks);

            return (CompilationInputs?)new CompilationInputs(
                AssemblyName: $"DynamicNode_{nodeName}",
                Sources: sourcesArray,
                SkeletonSource: skeleton,
                // The skeleton above is generated with codeFile:null, so its `using`s are
                // file-scoped to a tree that holds no user code. Under the per-file trees the
                // language service needs for Monaco positions that leaves every source without the
                // framework imports the emit path gives it by concatenation — the #1802 false FAIL.
                // Render the same scope as `global using` so both paths agree.
                GlobalUsingsSource: _attributeGenerator.GenerateGlobalUsingsSource(
                    strippedSources.Select(s => (string?)s.Code)),
                References: references,
                ParseOptions: parseOptions,
                CompilationOptions: compilationOptions,
                SourceVersions: versions)
            {
                // What a speculative compile rebuilds the package half from — never `references`,
                // which already holds this source set's package closure.
                HostReferences = [.. References],
                SkeletonNuGetReferences = [.. skeletonNugetRefs],
                SourceNuGetReferences = sourceNugetRefs.ToImmutable(),
            };
        });
    }

    /// <summary>
    /// Records the <see cref="NodeTypeValidatorAttribute"/> validators a loaded build declares, against
    /// the NodeType path it was compiled for and every NodeType path its provider attributes serve
    /// (MeshWeaver#9803). A no-op when the mesh registers no <see cref="NodeTypeValidatorRegistry"/>.
    /// </summary>
    private void RecordDeclaredValidators(
        string nodeTypePath, IReadOnlyList<NodeTypeConfiguration> configurations,
        IReadOnlyList<Type> assemblyTypes, bool publishesTheBuild)
    {
        var registry = hub.ServiceProvider.GetService<NodeTypeValidatorRegistry>();
        if (registry is null)
            return;
        var declared = NodeTypeValidatorRegistry.Discover(assemblyTypes);
        foreach (var path in configurations.Select(c => c.NodeType).Append(nodeTypePath)
                     .Where(p => !string.IsNullOrEmpty(p))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
            registry.Record(path, declared, publishesTheBuild);
        if (declared.Length > 0)
            logger.LogInformation(
                "NodeType {NodeTypePath} declares {Count} create validator(s): {Validators}",
                nodeTypePath, declared.Length, string.Join(", ", declared.Select(t => t.Name)));
    }

    /// <param name="generatedInputDigest">The stage-1 CONTENT KEY digest of the compile that
    /// produced these bytes (#1707 slice 4). A fresh emit takes it inline; a disk-cache hit
    /// RESTORES it from beside the bytes (<see cref="GeneratedInputDigestFile"/>, #3892), so the
    /// record this method stamps is the same either way — which matters because the record is a
    /// PRODUCER artifact that travels into published bundles.
    /// <para>It is still null on the ASSEMBLY-HYDRATION shortcut
    /// (<see cref="GetConfigurationsFromExistingAssembly"/>), which loads bytes an
    /// <c>IAssemblyStore</c> handed over with no local provenance. That path is a READER: its
    /// result supplies a hub configuration and is never stamped onto a NodeType (it also carries
    /// no <c>CompiledSources</c>, which is why stamping it would be catastrophic and nothing
    /// does). Null simply leaves the record without a content key; the toolchain entry still
    /// governs.</para></param>
    /// <param name="publishesTheBuild">🚨 True on the COMPILE path only
    /// (<see cref="CompileAndGetConfigurations"/>), for BOTH of its outcomes: a fresh emit, and a
    /// disk-cache hit whose producing digest matched this exact source snapshot — the same
    /// generation of this NodeType, so the older ones are genuinely superseded either way (and a
    /// declared-validator entry an older hydration left behind is replaced, MeshWeaver#9805). False on the
    /// assembly-HYDRATION shortcut (<see cref="GetConfigurationsFromExistingAssembly"/>), which is
    /// a READER of bytes an <c>IAssemblyStore</c> handed over. Reads must not re-order generations:
    /// a hydration scan that superseded a concurrently published rebuild is half of the
    /// ping-pong #4013 reports (the other half being the rebuild's own scan superseding the
    /// hydration's). See <c>ICompilationCacheService.PublishLoadContextForPath</c>.</param>
    private NodeCompilationResult? CompileResultFromAssembly(
        MeshNode node, string assemblyLocation, ActivityLog log,
        ImmutableDictionary<string, long> compiledSources,
        string? generatedInputDigest = null,
        bool publishesTheBuild = false,
        DependencyEdgeSet? dependencyEdges = null)
    {

            var nodeName = cacheService.SanitizeNodeName(node.Path);
            // The context the scan ran in, kept for the failure verdict: whether its package probe
            // was armed is exactly what tells "the build's packages never reached this process"
            // from "they did and still do not bind".
            NodeAssemblyLoadContext? scanned = null;

            try
            {
                // Load from the exact path recorded on the node, not from the shared
                // GetDllPath(nodeName) shorthand. Each release writes to a unique subdir
                // so V1 and V2 ALCs are separate; loading from the canonical shared path
                // would always return V1's assembly after V2 compiles. In-memory
                // assemblies keep the old keyed-by-nodeName path.
                // PIN the context across BOTH the load AND the GetTypes / MeshNodeProviderAttribute
                // scan below. A concurrent recompile/eviction/teardown must not Unload this context
                // while we reflect over its assembly, or the scan faults with
                // "TypeLoadException: could not load type '…MeshNodeProviderAttribute' … because the
                // format is invalid" (the flaky Orleans dynamic-compilation race). The pin releases
                // when this method returns; Dispose() drains pins before Unload().
                //
                // 🚨 Resolve and pin as ONE operation (PinForScan), never as two statements. This
                // used to resolve the context, then pin it — and an eviction landing in between
                // (a concurrent recompile superseding this assembly) made the pin throw on a
                // reference that was live one instruction earlier. The catch below then recorded
                // an EMPTY configuration list, which the per-instance activation path reads as
                // authoritative: the hub binds the mesh defaults and, because a hub resolves its
                // configuration exactly once at activation, serves "Area not found" for its whole
                // lifetime. That is #1151's residual — a freshly installed package's root left
                // without its own type's areas by a recompile it merely ran next to.
                using var pinned = cacheService.PinForScan(
                    nodeName,
                    assemblyLocation.StartsWith("memory://", StringComparison.Ordinal)
                        ? null
                        : assemblyLocation,
                    publishesTheBuild);
                var context = pinned.Context;
                scanned = context;
                var assembly = context.LoadNodeAssembly();
                if (assembly == null)
                {
                    // The WHY, read ONCE and used twice: on the log line below and on the verdict
                    // the record carries. It used to reach only the record, so the log — the one
                    // surface the incident watcher folds — named a list of "common causes" and
                    // never the actual one: 166 sightings on memex-cloud (2026-09-23/24, incident
                    // e114ad743fe17da3, MeshWeaver#1126) over a dozen NodeTypes, every one
                    // uninformative, and the types then read `Ok` again seconds later, so the
                    // record's copy of the cause was overwritten before anyone could read it.
                    var detail = context.LastLoadFailure
                        ?? "the build is not usable (corrupt cached .dll or a missing dependency)";
                    // Promoted from Warning → Error: this is the root cause that
                    // cascades into every downstream "SubscribeRequest timed out"
                    // for hubs of this NodeType. Log noise from the cascade was
                    // hiding this single offender — make it stand out so the
                    // operator sees the cause, not the symptoms.
                    logger.LogError(
                        "Failed to load assembly for {NodePath} — the per-node hub for this " +
                        "NodeType (and every instance of it) cannot activate. Subscribe / GetData " +
                        "calls to its grains will time out. Cause: {LoadFailure} " +
                        "(assembly {AssemblyLocation}).",
                        node.Path, detail, assemblyLocation);
                    // The build is NOT usable → record NO assembly. Downstream `ok` is
                    // `Error is null && !IsNullOrEmpty(AssemblyLocation)`, so a null location
                    // makes ok=false → CompilationStatus=Error, NO release, the emergency
                    // compilation-error overlay renders the failure on the Overview, and the
                    // first-build kickoff (gated on Status==null) does NOT retry. Recording the
                    // assemblyLocation here was the wedge: it read as success (Status=Ok) while the
                    // per-node hub could not actually activate against it → Subscribe parked.
                    // The WHY rides with the verdict: a 4 KiB file on a share with 3 MiB free is a
                    // full volume, not "a missing dependency", and the record is where the
                    // operator reads it (memex, 2026-09-08) — and, since #1126, the log line above.
                    return new NodeCompilationResult(null, [],
                        AppendError(log,
                            $"Failed to load assembly at {assemblyLocation} — {detail}",
                            "activity.compile.assemblyUnloadable",
                            ("path", assemblyLocation), ("detail", detail)),
                        compiledSources);
                }

                var configurations = new List<NodeTypeConfiguration>();
                // Enumerated ONCE, inside this try: a build whose types cannot all load throws here and
                // the catch below records no assembly (CompilationStatus Error), so nothing downstream —
                // the provider scan nor the declared-validator scan — reflects over a half-loadable build.
                var assemblyTypes = assembly.GetTypes();
                foreach (var type in assemblyTypes)
                {
                    if (typeof(MeshNodeProviderAttribute).IsAssignableFrom(type) && !type.IsAbstract)
                    {
                        var attribute = (MeshNodeProviderAttribute?)Activator.CreateInstance(type);
                        if (attribute != null)
                        {
                            foreach (var meshNode in attribute.Nodes)
                            {
                                var hubConfig = meshNode.HubConfiguration;
                                if (hubConfig != null)
                                {
                                    configurations.Add(new NodeTypeConfiguration
                                    {
                                        NodeType = meshNode.Path,
                                        DataType = typeof(object),
                                        HubConfiguration = hubConfig,
                                        DisplayName = meshNode.Name,
                                        Icon = meshNode.Icon,
                                    });
                                }
                            }
                        }
                    }
                }

                logger.LogDebug("Extracted {Count} NodeTypeConfigurations from {AssemblyLocation}",
                    configurations.Count, assemblyLocation);

                // MeshWeaver#9803 — the validators this build DECLARES for its NodeType
                // ([NodeTypeValidator] INodeValidator classes in its Source/). A node-native package has
                // no DI container to register them in, so the create chain reads them from this
                // process-wide registry, keyed by the NodeType path the build serves. Only the published
                // generation replaces an entry; a hydration (possibly an older pinned release) only
                // fills a missing one.
                RecordDeclaredValidators(node.Path, configurations, assemblyTypes, publishesTheBuild);

                // The per-type DEPENDENCY RECORD (#1707 slice 2), read off the EMITTED assembly's
                // AssemblyRef table — Roslyn emits a ref only for assemblies the produced code
                // actually uses, so this is the pruned, true dependency set, computed here where
                // the assembly is already loaded for the attribute scan (both disk and memory
                // modes, and the hydration shortcut, funnel through this method).
                var dependencies = Compiler.CompiledDependencies.Compute(
                    assembly.GetReferencedAssemblies().Select(n => n.Name),
                    NodeTypeCompilationHelpers.DependencyIdResolverOf(hub),
                    NodeTypeCompilationHelpers.ProcessToolchainId,
                    // The CONTENT KEY (#1707 slice 4) is completed here: stage 1 came from the
                    // emit, and the PRUNED reference surfaces are the record's own entries — the
                    // set Roslyn proved the bytes actually bind.
                    generatedInputDigest);

                return new NodeCompilationResult(
                    assemblyLocation, configurations, log, compiledSources,
                    CompiledDependencies: dependencies)
                {
                    // The edges are stamped with the identity of the bytes they were read from —
                    // the value the settle writes as LatestAssemblyMvid (ServedBuildIdentity, read
                    // from the file), or the loaded image's own MVID for an in-memory build.
                    DependencyEdges = dependencyEdges is null
                        ? null
                        : dependencyEdges with
                        {
                            BuildMvid = ServedBuildIdentity.OfFile(assemblyLocation)
                                ?? assembly.ManifestModule.ModuleVersionId.ToString("N"),
                            InputDigest = generatedInputDigest,
                        },
                };
            }
            catch (Exception ex)
            {
                // The assembly loaded but its types can't be realised — typically a MISSING
                // DEPENDENCY (e.g. a referenced package that isn't deployed). Surface the loader
                // detail so the overlay Overview names the actual problem ("could not load type X").
                // Record NO assembly (location null): ok=false → CompilationStatus=Error, NO release,
                // the overlay renders the failure, and the kickoff does not retry (Status != null).
                var detail = ex is System.Reflection.ReflectionTypeLoadException rtl
                    ? string.Join("; ", rtl.LoaderExceptions
                        .Where(e => e is not null).Select(e => e!.Message).Distinct())
                    : ex.Message;
                // #5212 shape b: an image that EMITTED and then cannot be loaded ("format is
                // invalid") is the one exit of the #890 process fault the emit canary never sees —
                // nothing threw inside Emit. Probe the shared compiler with a known-good source so
                // the line says whether the process, not this type, is what broke.
                // Keyed on the exception TYPE where the runtime gives one (BadImageFormatException,
                // directly or as a loader exception), and on the loader's message for the
                // TypeLoadException shape, which carries no distinguishing type or HResult. .NET
                // ships CoreLib's messages in English only, but the wording can change between
                // runtime versions — NodeTypeCompilation.md records that assumption.
                var invalidImage = ex is BadImageFormatException
                    || (ex is System.Reflection.ReflectionTypeLoadException loadFailure
                        && loadFailure.LoaderExceptions.Any(e => e is BadImageFormatException))
                    || detail.Contains("format is invalid", StringComparison.Ordinal);
                var processProbe = invalidImage
                    ? " — " + EmitPipeline.ProbeEmittedImageLoads()
                    : "";
                logger.LogWarning(ex,
                    "Failed to extract NodeTypeConfigurations from {AssemblyLocation}: {Detail}{ProcessProbe} "
                    + "[NuGet: {PackageProbe}]",
                    assemblyLocation, detail, processProbe, DescribePackageProbe(assemblyLocation, scanned));
                return new NodeCompilationResult(null, [],
                    AppendError(log, $"Failed to load the compiled assembly — {detail}",
                        // The loader's own exception text rides verbatim behind a translated lead.
                        "activity.compile.assemblyLoadFailed", ("detail", detail)),
                    compiledSources);
            }
    }

    /// <summary>
    /// The package-probe state of a failed scan, for its log line: which <c>#r "nuget:"</c> packages
    /// the build records (<see cref="NuGetBuildRecord"/>) and where the context's probing directories
    /// came from. "records none" on a build that needs a package means the bytes predate the record;
    /// "probe NOT armed" on one that records packages means the probe never reached this context.
    /// </summary>
    private static string DescribePackageProbe(string assemblyLocation, NodeAssemblyLoadContext? context)
    {
        var recorded = BuildPackageProbing.RecordedReferences(assemblyLocation);
        var packages = recorded.Count == 0
            ? "the build records no package"
            : "the build records " + string.Join("; ", recorded.Select(NuGetBuildRecord.Format));
        var probe = context switch
        {
            null => "no load context",
            { HasBuildProbingDirectories: true } => "probe armed from the build's record",
            { HasProbingDirectories: true } => "probe armed from the node-wide registration only",
            _ => "probe NOT armed",
        };
        return packages + "; " + probe;
    }

    /// <summary>
    /// Stage: resolve <c>@@</c> include references reactively, file by file, preserving order.
    /// Each include lookup composes via <see cref="ResolveCodeIncludes"/> (already an
    /// <c>IObservable&lt;string&gt;</c>) — no await.
    ///
    /// <para>Shared by the EMIT path (<see cref="CompileCore"/>) and the re-evaluation lane's
    /// regeneration (<see cref="RegenerateGeneratedInputDigest"/>) so the two cannot resolve
    /// includes differently — a regenerated input that expanded includes differently from the
    /// compile would produce a content key that never matches, i.e. a permanent rebuild.</para>
    /// </summary>
    private IObservable<List<CodeConfiguration>> ResolveIncludesForCodeFiles(
        List<CodeConfiguration> codeFiles, string anchorPath, IDictionary<string, string>? closure = null)
    {
        if (codeFiles.Count == 0)
            return Observable.Return(codeFiles);

        IObservable<List<CodeConfiguration>> includeChain =
            Observable.Return(new List<CodeConfiguration>(codeFiles.Count));
        foreach (var codeFile in codeFiles)
        {
            var cf = codeFile;
            includeChain = includeChain.SelectMany(acc =>
                ResolveCodeIncludes(cf.Code!, new HashSet<string>(), anchorPath, closure)
                    .Select(resolvedCode =>
                    {
                        acc.Add(resolvedCode != cf.Code ? cf with { Code = resolvedCode } : cf);
                        return acc;
                    }));
        }
        return includeChain;
    }

    /// <summary>
    /// The generated compilation input as TEXT, plus the <c>#r "nuget:"</c> references extracted
    /// from it — everything the skeleton generator and the directive parser decide, and nothing
    /// that touches the network or the disk.
    ///
    /// <para>Strips <c>#r "nuget:…"</c> directives: Roslyn compilation (unlike scripting) does not
    /// process them; the caller resolves them and <c>RunSourceGenerators</c> discovers any generator
    /// among them. The source generators NodeTypes DECLARED for this compile
    /// (<paramref name="declaredGenerators"/>, policy <c>declared-source-generators</c>) are stamped
    /// into the text (<see cref="DeclaredGenerators.Stamp"/>), so the content key covers them.</para>
    ///
    /// <para>🚨 <b>Shared with the re-evaluation lane</b> (#1976): the content key is a hash of
    /// THIS text, so the lane's regeneration and the compile MUST produce it from the same code.
    /// Two implementations would drift into a key that never matches, and a key that never matches
    /// is a permanent rebuild — the failure this whole mechanism exists to remove.</para>
    /// </summary>
    private (string Source, NuGetPackageReference[] NuGetReferences) PrepareGeneratedSource(
        MeshNode node,
        CodeConfiguration? codeFile,
        string? hubConfiguration,
        IReadOnlyList<ContentCollectionConfig>? contentCollections,
        IReadOnlyList<DeclaredGenerator> declaredGenerators)
    {
        var rawSource = _attributeGenerator.GenerateAttributeSource(
            node, codeFile, hubConfiguration, contentCollections);
        var (source, extractedRefs) = NuGetDirectiveParser.Extract(rawSource);
        var nugetRefList = extractedRefs.ToList();
        // 🚨 The references are RECORDED in the build (NuGetBuildRecord): every reader of the bytes —
        // another replica, this one after a restart, the start-up registration pass — resolves the
        // package closure from them before it loads (EnsureBuildPackageProbing). Stamped into the
        // TEXT, so the content key covers it and a build from before the stamp is rebuilt, not adopted.
        return (DeclaredGenerators.Stamp(NuGetBuildRecord.Stamp(source, nugetRefList), declaredGenerators),
            [.. nugetRefList]);
    }

    /// <summary>
    /// 🚨 THE CONTENT KEY's first stage (#1707 slice 4) — the last point at which the fully
    /// generated input exists as text, and before a single Roslyn call. It keys the exact thing the
    /// toolchain's full-MVID proxy stands in for: what Roslyn is actually fed. The NuGet-resolved
    /// assemblies ride in as generator candidates, so a change in what a <c>#r "nuget:"</c>
    /// resolves to moves the key (the same set <c>RunSourceGenerators</c> loads — one resolution, no
    /// drift). A declared generator is in the TEXT (<see cref="PrepareGeneratedSource"/>).
    ///
    /// <para>ONE function, called by the compile that STAMPS the key and by the re-evaluation lane
    /// that READS it (#1976) — see <see cref="PrepareGeneratedSource"/>.</para>
    /// </summary>
    /// <remarks>The digest reads one MVID per generator assembly; <paramref name="ct"/> is checked
    /// before each read, so a drain ends it between files. It never changes WHICH files are read.</remarks>
    private static string GeneratedInputDigestOf(
        string assemblyName, string source, IReadOnlyList<string> nugetAssemblyPaths, CancellationToken ct)
        => GeneratedInputIdentity.OfGeneratedInput(
            assemblyName,
            source,
            EmitPipeline.OptionsFingerprint,
            GeneratedInputIdentity.CompilerIdentity,
            GeneratedInputIdentity.AssemblyFileIdentities(
                CheckingEach(GeneratorPipeline.DigestedGeneratorPaths(nugetAssemblyPaths, ct), ct)));

    /// <summary>
    /// <paramref name="source"/>, checking <paramref name="ct"/> before each element is handed out —
    /// how a consumer that does one file read per element (a reference set, an MVID digest) stops
    /// between files on the pool's cancel without a token parameter of its own.
    /// </summary>
    private static IEnumerable<string> CheckingEach(IEnumerable<string> source, CancellationToken ct)
    {
        foreach (var item in source)
        {
            ct.ThrowIfCancellationRequested();
            yield return item;
        }
    }

    /// <summary>
    /// 🚨 THE RE-EVALUATION LANE's regeneration entry point (#1976): the stage-1 CONTENT-KEY
    /// digest of what a compile of <paramref name="node"/> would be handed RIGHT NOW — without
    /// compiling, without emitting, and without touching the assembly store.
    ///
    /// <para><b>Why this has to exist as its own entry point.</b> The digest was taken INLINE,
    /// three statements before Roslyn, so the only way to learn a type's live content key was to
    /// compile it — which is precisely the work the key exists to avoid. Every rebuild-or-not
    /// consumer in the framework is deliberately metadata-only, so the key was stamped on every
    /// compile and compared by nothing (#1707 residual 2, "the guard that cannot fail"). This is
    /// the missing half.</para>
    ///
    /// <para><b>It runs the SAME code the compile runs</b> — source discovery, the shaping fold,
    /// <c>@@</c>-include expansion (<see cref="ResolveIncludesForCodeFiles"/>), the skeleton
    /// generator and the <c>#r</c> strip (<see cref="PrepareGeneratedSource"/>), and the digest
    /// itself (<see cref="GeneratedInputDigestOf"/>) — because a second implementation would drift
    /// into a key that never matches, and a key that never matches is a permanent rebuild.</para>
    ///
    /// <para>🚨 <b>100% reactive — NO <c>await</c>, and no Roslyn.</b> This is the
    /// <c>AssembleCompilationInputs</c> shape, not the emit shape: the only async leaf is the NuGet
    /// restore (network IO), it runs ONLY when a <c>#r "nuget:"</c> directive is actually present,
    /// and it is bridged through <see cref="IIoPool"/> exactly as that method's is — the common
    /// case never leaves the observable chain. The emit path's deliberate <c>OnThreadPool</c>
    /// exception does NOT apply here: it exists because the synchronous, multi-second Roslyn Emit
    /// parked on the compile pool's own gate, and there is no Emit on this path.</para>
    ///
    /// <para>Emits <c>null</c> for INCONCLUSIVE, never an exception: an unestablished source set,
    /// a dead discovery query, a NuGet resolve that will not answer inside the bound. Null is the
    /// safe direction — <see cref="ContentKeyReevaluation"/> reads it as "cannot compare" and the
    /// caller keeps whatever it would have done without the lane. It is emphatically NOT a
    /// swallow: the reason is logged, and an inconclusive answer can never carry a build
    /// forward.</para>
    ///
    /// <para>Cold: nothing is regenerated until the caller subscribes.</para>
    /// </summary>
    /// <param name="node">The NodeType's own MeshNode.</param>
    internal IObservable<string?> RegenerateGeneratedInputDigest(MeshNode node)
    {
        var ntDef = node.ContentAs<NodeTypeDefinition>(JsonOptions);
        return ntDef is null
            ? Observable.Return<string?>(null)
            : RegenerateCapturedInputDigest(node, ntDef, node.Path, sourcesOverride: null)
                .Select(input => input?.Digest);
    }

    /// <summary>One regenerated compile input: its content-key digest and the fingerprint of the
    /// source it was generated from.</summary>
    private sealed record RegeneratedInput(string Digest, string? SourceFingerprint);

    // The cache check supplies the snapshot already captured by this compile. Re-evaluation
    // retains its existing discovery path; both callers use the same shaping and digest logic.
    private IObservable<RegeneratedInput?> RegenerateCapturedInputDigest(
        MeshNode node, NodeTypeDefinition? ntDef, string selfPath,
        IReadOnlyList<MeshNode>? sourcesOverride)
    {
        // An absent/unresolved definition is not an empty configuration. The cache cannot
        // establish input equality until the definition itself is known; compile as before.
        if (ntDef is null)
            return Observable.Return<RegeneratedInput?>(null);

        var assemblyName = $"DynamicNode_{cacheService.SanitizeNodeName(node.Path)}";
        return BoundLeg(
                _ => SnapshotSources(ntDef, selfPath, sourcesOverride)
                    .Select(matches => matches as IReadOnlyList<MeshNode> ?? matches.ToList())
                    // The same declared-generator resolution the compile makes, so the regenerated
                    // key carries the same stamp.
                    .SelectMany(nodes =>
                    {
                        var collected = NodeCompileShaping.CollectCompileSources(nodes, node.Path, logger);
                        var closure = new Dictionary<string, string>(StringComparer.Ordinal);
                        return ResolveIncludesForCodeFiles(collected.Sources, node.Path, closure)
                            .SelectMany(codeFiles => ResolveDeclaredGenerators(selfPath, ntDef,
                                    [.. collected.MatchedPaths, .. closure.Keys])
                                .Select(declaredGenerators => (
                                    Prepared: PrepareGeneratedSource(
                                        node, NodeCompileShaping.CombineSources(codeFiles),
                                        ntDef.Configuration, ntDef.ContentCollections, declaredGenerators),
                                    SourceFingerprint: SourceFingerprintOfCompile(
                                        nodes, node.Path, codeFiles, closure))));
                    })
                    .SelectMany(input => DigestOf(input.Prepared)
                        .Select(digest => new RegeneratedInput(digest, input.SourceFingerprint)))
                    .Take(1),
                _cacheOptions.RoslynCompileTimeout, "regenerate-content-key", node.Path)
            .Select(input => (RegeneratedInput?)input)
            .Catch<RegeneratedInput?, Exception>(ex =>
            {
                logger.LogInformation(ex,
                    "Re-evaluation for {NodePath}: the compile input could not be regenerated, so "
                    + "the content key has no live counterpart — no input equality is established",
                    node.Path);
                return Observable.Return<RegeneratedInput?>(null);
            });

        IObservable<string> DigestOf((string Source, NuGetPackageReference[] NuGetReferences) prepared) =>
            prepared.NuGetReferences.Length == 0
                ? Observable.Return(
                    GeneratedInputDigestOf(assemblyName, prepared.Source, [], CancellationToken.None))
                : nugetResolver
                    .Resolve(prepared.NuGetReferences)
                    // The digest reads the generator assemblies (their MVIDs); a warm
                    // resolution replays on the subscriber's thread, so the read is a
                    // blocking leaf on the file-system lane, entered only once the
                    // resolution has emitted.
                    .SelectMany(resolved => _fileSystemPool.InvokeBlocking(ct => GeneratedInputDigestOf(
                        assemblyName, prepared.Source, resolved.AssemblyPaths, ct)));
    }

    /// <summary>
    /// Compiles CodeConfiguration into an assembly using Roslyn.
    /// Supports both disk-based and in-memory compilation.
    /// </summary>
    private Task<CompileEmit> CompileAsync(
        CodeConfiguration? codeFile,
        string? hubConfiguration,
        IReadOnlyList<ContentCollectionConfig>? contentCollections,
        MeshNode node,
        IReadOnlyList<DeclaredGenerator> declaredGenerators,
        CpuLaneWait laneWait,
        CancellationToken ct,
        DependencyInputs dependencyInputs)
    {
        var nodeName = cacheService.SanitizeNodeName(node.Path);
        // Single-flight: GetOrAdd with Lazy<T> ensures the factory runs at
        // most once even under concurrent entry. All callers receive the
        // SAME Task and await its result. The continuation evicts the entry
        // once the task settles so a future invalidation triggers a fresh
        // compile instead of returning the stale completed task.
        var lazy = _inflightCompiles.GetOrAdd(nodeName, n =>
            new Lazy<InflightCompile>(() => new InflightCompile(
                RunCompileAndEvict(codeFile, hubConfiguration, contentCollections, node, declaredGenerators, n, laneWait, ct, dependencyInputs),
                laneWait)));
        var inflight = lazy.Value;
        // A caller that joined a compile already in flight times its bound against the LEADER's
        // lane moments — its own laneWait is never marked by anyone else.
        if (!ReferenceEquals(inflight.LaneWait, laneWait))
            laneWait.Follow(inflight.LaneWait);
        return inflight.Task;
    }

    private async Task<CompileEmit> RunCompileAndEvict(
        CodeConfiguration? codeFile,
        string? hubConfiguration,
        IReadOnlyList<ContentCollectionConfig>? contentCollections,
        MeshNode node,
        IReadOnlyList<DeclaredGenerator> declaredGenerators,
        string nodeName,
        CpuLaneWait laneWait,
        CancellationToken ct,
        DependencyInputs dependencyInputs)
    {
        try
        {
            return await CompileAsyncCore(codeFile, hubConfiguration, contentCollections, node, declaredGenerators, nodeName, laneWait, ct, dependencyInputs);
        }
        finally
        {
            _inflightCompiles.TryRemove(nodeName, out _);
        }
    }

    private async Task<CompileEmit> CompileAsyncCore(
        CodeConfiguration? codeFile,
        string? hubConfiguration,
        IReadOnlyList<ContentCollectionConfig>? contentCollections,
        MeshNode node,
        IReadOnlyList<DeclaredGenerator> declaredGenerators,
        string nodeName,
        CpuLaneWait laneWait,
        CancellationToken ct,
        DependencyInputs dependencyInputs)
    {
        if (cacheService.IsDiskCacheEnabled)
        {
            cacheService.EnsureCacheDirectoryExists();
        }

        ct.ThrowIfCancellationRequested();

        // Generate full source with MeshNodeProviderAttribute (including content collections) and
        // extract/strip the `#r "nuget:"` directives — see PrepareGeneratedSource, which the
        // re-evaluation lane shares so a regenerated content key cannot drift from a stamped one.
        var (source, nugetRefs) = PrepareGeneratedSource(
            node, codeFile, hubConfiguration, contentCollections, declaredGenerators);
        // ONE snapshot: the references Roslyn compiles against and the module files the edge
        // extraction names as modules come from the same enumeration of the installed modules.
        var referenceSnapshot = ReferenceSnapshot;
        IEnumerable<MetadataReference> references = referenceSnapshot.References;
        IReadOnlyList<string> nugetAssemblyPaths = [];
        if (nugetRefs.Length > 0)
        {
            var resolved = await nugetResolver.Resolve(nugetRefs).Await(ct);
            // One assembly per name, the copy the load context binds at run time: a closure assembly
            // the host set already provides (System.Text.Json,
            // Microsoft.Extensions.DependencyInjection.Abstractions, …) is not referenced a second
            // time — CompileReferences.WithPackageAssemblies. The generator candidates and the
            // content key keep the full resolution, exactly as the bake does.
            references = CompileReferences.WithPackageAssemblies(referenceSnapshot.References, resolved.AssemblyPaths);
            nugetAssemblyPaths = resolved.AssemblyPaths;
            cacheService.RegisterProbingDirectories(nodeName, resolved.ProbingDirectories);
        }

        // Write source file for debugging (only for disk cache)
        var sourcePath = cacheService.GetSourcePath(nodeName);
        if (cacheService.IsDiskCacheEnabled && _cacheOptions.EnableSourceDebugging)
        {
            await File.WriteAllTextAsync(sourcePath, source, ct);
            logger.LogDebug("Wrote source file for debugging: {SourcePath}", sourcePath);
        }

        logger.LogInformation("Compiling assembly for {NodeName} ({Mode}, {NuGetRefs} NuGet refs)",
            nodeName, cacheService.IsDiskCacheEnabled ? "disk" : "in-memory", nugetRefs.Length);

        // 🚨 THE CPU-BOUND HALF RUNS ON THE CPU LANE — a dedicated thread, BOUNDED. Everything above
        // is IO (NuGet restore, the debug source write) and may resume on any pool thread; everything
        // in EmitCompiled is synchronous Roslyn work (generators, bind, emit) that holds its thread
        // for the whole compile. Before #5327 it ran on whatever ThreadPool worker the debug write's
        // await resumed on; #5327 moved it to CompileThread, which is off the pool but UNBOUNDED — one
        // new thread per distinct NodeType compiling at once, hundreds on a roll. The CompileCpu lane
        // keeps it off the pool AND caps it at IoPoolOptions.CompileCpu (processor count); the rest
        // queue. EmitCompiled does nothing but compute and write its own artifact — no pool call, no
        // mesh read — so it can never wait on another lane leaf (the nested-gate deadlock the Compile
        // pool hit). Doc/Architecture/CompileOffTheThreadPool.
        //
        // The two marks tell the roslyn-compile bound (CpuLaneBound) where the queue
        // starts and ends, so a compile waiting its turn for a slot is never timed out as "hung".
        laneWait.MarkQueued();
        return await _cpuLane
            .InvokeBlocking(laneCt =>
            {
                laneWait.MarkAdmitted();
                // The lane's token (pool drain) AND the compile's own bound (BoundLeg) both stop Roslyn.
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, laneCt);
                return EmitCompiled(
                    node, nodeName, source, references, nugetAssemblyPaths, declaredGenerators, sourcePath, dependencyInputs,
                    referenceSnapshot.ModuleLocations, linked.Token);
            })
            .Await(ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The synchronous, CPU-bound half of <see cref="CompileAsyncCore"/>: parse, source generators,
    /// emit and the disk/in-memory publish. Called ONLY on a CPU-lane thread (<see cref="IoPoolNames.CompileCpu"/>).
    /// </summary>
    private CompileEmit EmitCompiled(
        MeshNode node,
        string nodeName,
        string source,
        IEnumerable<MetadataReference> references,
        IReadOnlyList<string> nugetAssemblyPaths,
        IReadOnlyList<DeclaredGenerator> declaredGenerators,
        string sourcePath,
        DependencyInputs dependencyInputs,
        ImmutableArray<string> moduleLocations,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // Parse + compile via the toolchain (EmitPipeline, #1707) — source path and encoding
        // embedded (critical for PDB source linking); canonical options; generators applied.
        var assemblyName = $"DynamicNode_{nodeName}";

        // The content key's first stage, taken HERE — see GeneratedInputDigestOf.
        var generatedInputDigest =
            GeneratedInputDigestOf(assemblyName, source, nugetAssemblyPaths, ct);
        var authored = EmitPipeline.CreateEmitCompilation(
            source,
            assemblyName,
            references,
            parsePath: cacheService.IsDiskCacheEnabled && _cacheOptions.EnableSourceDebugging ? sourcePath : "",
            ct);
        // A different build of a generator another NodeType already loaded into this process throws
        // SourceGeneratorBuildConflictException (a CompilationException) naming both NodeTypes, and
        // the terminal write-back parks this one at CompilationStatus=Error with that message (#7444).
        // A DECLARED generator whose sources do not compile throws a CompilationException naming
        // the declaring type, which parks this one the same way.
        var compilation = GeneratorPipeline.RunSourceGeneratorsWithNodeOutput(
            authored, nugetAssemblyPaths, declaredGenerators, _generatorLedger, node.Path, logger, ct,
            out var nodeGeneratedTrees);
        // Option C (Doc/Architecture/InMeshImpersonation): references to impersonation APIs in the
        // AUTHORED source AND in what a NODE-SUPPLIED generator (one the node #r'd) emitted — judged
        // after generation, because such a generator's output is the author's code (#6619 review);
        // only the platform's built-in generators' output is left out. Before anything is emitted.
        // LogOnly logs; Enforce refuses an untrusted NodeType here, which parks it at
        // compilationStatus Error naming the reference.
        // GetRequiredService, not GetService: every hub registers an AccessService
        // (MessageHubConfiguration.ConfigureServices), so a provider without one is a misbuilt host —
        // and a security check that an absent dependency switches off in silence is no check.
        if (hub.ServiceProvider.GetRequiredService<AccessService>().ImpersonationGuard is
            { Mode: not InMeshImpersonationMode.Off } guard)
            guard.CheckCompiled(InMeshImpersonationGuard.NodeTypeLoadContextPrefix + nodeName, node.Path,
                InMeshImpersonationReferences.Find(compilation, authored.SyntaxTrees.Concat(nodeGeneratedTrees), ct)
                    .Select(r => r.ToString()).ToList());
        OnEmitStarting?.Invoke(compilation);

        string? actualPath;
        // The compile's own diagnostics, on the way to the activity. Empty is a real answer here —
        // it means the compiler produced none, not that nobody looked.
        IReadOnlyList<string> warnings = [];
        // The emitted bytes, for the platform/package edges (read off the image's AssemblyRefs).
        Func<Stream>? emittedImage;
        if (cacheService.IsDiskCacheEnabled)
        {
            var emitted = default(EmittedArtifact);
            actualPath = EmitPipeline.EmitToDiskWithRetry(
                cacheService.CacheDirectory, nodeName, EmitPipeline.DiskEmitAttempts, logger,
                stagingDir =>
                {
                    emitted = EmitPipeline.EmitCompilationToDirectory(
                        compilation, nodeName, node.Path, stagingDir, [], ct, _captureEmitFailure);
                    // 🚨 The CONTENT KEY's stage-1 digest, recorded BESIDE the bytes it describes
                    // (#3892) — written into the STAGING directory, so the atomic rename that
                    // publishes the assembly publishes its provenance with it and a concurrent
                    // reader can never see one without the other. A write fault propagates:
                    // EmitToDiskWithRetry discards the staging directory and the compile fails,
                    // which is the same verdict a lost DLL write gets. An artifact whose
                    // provenance cannot be recorded is not published — that is what keeps the
                    // dependency record identical whether these bytes are used now or restored
                    // from the cache an hour later.
                    GeneratedInputDigestFile.Write(stagingDir, nodeName, generatedInputDigest);
                    return emitted;
                });
            // Rendered for the ACTIVITY here — capped, one line each. The artifact carries the
            // structured, uncapped set because the BUILD lane ratchets on diagnostic ids; the
            // activity a human opens keeps the cap it has always had.
            warnings = EmitPipeline.Report(emitted.Warnings);
            var publishedPath = actualPath;
            emittedImage = () => File.OpenRead(publishedPath);
        }
        else
        {
            // The in-memory path compiles the same tree, so it must report the same diagnostics —
            // a warning that appears only when the disk cache is on would be a warning that depends
            // on a deployment's caching mode, which is exactly the kind of difference nobody finds.
            warnings = EmitPipeline.Warnings(compilation.GetDiagnostics(ct));
            var (assemblyBytes, pdbBytes) = EmitPipeline.EmitToMemory(compilation, node.Path, ct);
            cacheService.LoadAssemblyFromBytes(nodeName, assemblyBytes, pdbBytes);
            actualPath = $"memory://{nodeName}";
            emittedImage = () => new MemoryStream(assemblyBytes, writable: false);
        }

        logger.LogInformation("Successfully compiled assembly for {NodePath} to {ActualPath}", node.Path, actualPath);
        return new CompileEmit(actualPath, generatedInputDigest, warnings,
            // Authored + NODE-SUPPLIED generator output (the author's code, as the impersonation scan
            // above already treats it); the platform's built-in generators' output is left out.
            ExtractDependencyEdges(compilation, authored.SyntaxTrees, nodeGeneratedTrees, node.Path, references, moduleLocations,
                nugetAssemblyPaths, emittedImage, dependencyInputs, ct));
    }

    /// <summary>
    /// The FORWARD dependency edges of the compile that just emitted (<c>Doc/Architecture/DependencyGraph</c>),
    /// read off the same compilation on the same CPU-lane thread. The emit has already succeeded,
    /// so a failure HERE must not fail the compile: it is logged at Error, naming the type, and
    /// the build carries no edge set — which a reader sees as "not extracted for this build",
    /// never as "depends on nothing".
    /// </summary>
    private DependencyEdgeSet? ExtractDependencyEdges(
        CSharpCompilation compilation,
        IEnumerable<SyntaxTree> authoredTrees,
        IReadOnlyCollection<SyntaxTree> nodeGeneratedTrees,
        string nodePath,
        IEnumerable<MetadataReference> references,
        ImmutableArray<string> moduleLocations,
        IReadOnlyList<string> nugetAssemblyPaths,
        Func<Stream> emittedImage,
        DependencyInputs inputs,
        CancellationToken ct)
    {
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            // The module files of the SAME snapshot the references were composed from — never a
            // re-read of the live installed set, which a module swap during the compile has moved.
            // The package files are this compile's own `#r "nuget:"` resolution.
            var classes = DependencyReferenceClasses.Of(references, moduleLocations, nugetAssemblyPaths);
            var edges = DependencyEdgeExtraction.Extract(
                compilation, authoredTrees, nodePath, inputs.Roots, inputs.Includes, classes, emittedImage,
                nodeGeneratedTrees, ct);
            logger.LogDebug(
                "Dependency edges for {NodePath}: {EdgeCount} edge(s), {Included} included without use, in {Ms}ms",
                nodePath, edges.Edges.Count, edges.IncludedWithoutUse.Count, clock.ElapsedMilliseconds);
            return edges;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex,
                "Dependency-edge extraction for {NodePath} failed after a successful emit — the build "
                + "carries NO edge set, so readers of the dependency graph see this type as not "
                + "extracted for this build", nodePath);
            return null;
        }
    }
}
