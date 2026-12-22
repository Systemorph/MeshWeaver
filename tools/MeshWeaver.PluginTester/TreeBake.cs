using MeshWeaver.Mesh.Threading;
using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Reflection;
using MeshWeaver.Compiler;
using MeshWeaver.GitSync;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Mesh;
using MeshWeaver.NuGet;
using MeshWeaver.Plugin.Packaging;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MeshWeaver.PluginTester;

/// <summary>
/// The COMPILER-DRIVEN bake (#1763): read a checkout's node trees, compile every dynamic NodeType
/// with <see cref="MeshWeaver.Compiler"/>, emit DLL + PDB, and write the SAME prebuilt-assembly
/// bundles <c>BakeOutput</c> writes — <c>&lt;package&gt;.zip</c> per package plus
/// <c>framework-mvid.txt</c>, keyed to this process's framework build identity, carrying the
/// per-type dependency records (#1719).
///
/// <para><b>No mesh anywhere in this path.</b> No <c>MeshBuilder</c>, no <c>AddGraph()</c>, no
/// import, no hub scheduler, no per-type activation. That is the whole point of the issue: bake is
/// a build step, and the mesh's job is to CONSUME a bake, not to produce one. The gate
/// (<see cref="PluginGateRunner"/>) still stands up a mesh, because rendering a layout area and
/// executing a <c>Tests</c> area are genuine runtime behaviours — producing an assembly is not.</para>
///
/// <para><b>The output format is frozen.</b> <see cref="BundleWriter"/> is the same writer, the
/// framework identity is the same <c>PrebuiltAssemblySeeder.LiveFrameworkMvid</c> reading, and the
/// dependency record is the same <see cref="CompiledDependencies"/> computation over the emitted
/// assembly's AssemblyRef table. <c>ShippedPrebuiltBundles</c>, <c>PluginBundleClient.Adopt</c> and
/// <c>PrebuiltAssemblySeeder</c> cannot tell which producer wrote a bundle — and must not.</para>
///
/// <para><b>The emergency path is untouched.</b> A live instance with no usable artifact still
/// compiles its own; #1707 requires it ("there will always be code without any CI"). This removes
/// the mesh from the BUILD lane, not the recovery lane.</para>
/// </summary>
public static class TreeBake
{
    /// <summary>Options for one compiler-driven bake.</summary>
    public sealed record Options
    {
        /// <summary>The checkout root holding the node-repo packages.</summary>
        public required string RepoRoot { get; init; }

        /// <summary>Directory the bundles + <c>framework-mvid.txt</c> are written into.</summary>
        public required string OutputDirectory { get; init; }

        /// <summary>Commit recorded in each bundle manifest for provenance.</summary>
        public string? SourceSha { get; init; }

        /// <summary>Progress sink.</summary>
        public TextWriter Output { get; init; } = Console.Out;

        /// <summary>Diagnostics.</summary>
        public ILogger Logger { get; init; } = NullLogger.Instance;

        /// <summary>Factory for the leaf loggers the toolchain's own services want (the NuGet
        /// resolver). Null keeps them silent.</summary>
        public ILoggerFactory? LoggerFactory { get; init; }

        /// <summary>
        /// The module assemblies this bake compiles against, as RESOLVED file paths — build them
        /// with <see cref="TesterModules.ResolvedPaths"/>, which is the one list the gate reads too.
        ///
        /// <para>A module lives under <c>modules/&lt;name&gt;/</c> and is therefore NOT in
        /// <c>TRUSTED_PLATFORM_ASSEMBLIES</c>, so it reaches the compile only by being composed in
        /// — see <see cref="InstalledModuleAssembly"/>, which names this as its first purpose.</para>
        ///
        /// <para>🚨 Already-resolved PATHS, not entry names, and deliberately so: resolving means
        /// calling <c>MeshBuilder.ResolveModulePath</c>, and <c>MeshFreeBakePathTest</c> fails the
        /// build if anything reachable from <see cref="Run"/> so much as NAMES a mesh type. That
        /// guard is right — a bake is a build step and must not touch a mesh — so resolution
        /// happens at the CLI boundary and the bake receives the answer.</para>
        /// </summary>
        public IReadOnlyList<string> ModuleAssemblyPaths { get; init; } = [];

        /// <summary>
        /// The PLATFORM HOST's application directory to compile against and address the bake to —
        /// a portal image's <c>/app</c>, extracted or mounted (#3022). Null (the default) makes
        /// this process the host, exactly as before: correct only when the process IS the platform.
        ///
        /// <para>With it, the reference set is that directory plus <see cref="SharedFrameworksRoot"/>
        /// (never this process's TPA), <c>framework-mvid.txt</c> carries THAT host's identity, and
        /// every dependency record is computed against its manifest and MVIDs — see
        /// <see cref="BakeHost"/>, which also refuses a host whose toolchain this process is not
        /// running.</para>
        /// </summary>
        public string? AppDirectory { get; init; }

        /// <summary>
        /// The platform host's <c>&lt;dotnet root&gt;/shared</c> — its IMPLEMENTATION frameworks,
        /// which the bake compiles against exactly as the host's own runtime compile does. Required
        /// with <see cref="AppDirectory"/>; the running runtime's root is deliberately never
        /// inferred (it is the right answer only inside the host's own image, and a console
        /// runtime lacks the ASP.NET Core framework a portal compiles against).
        /// </summary>
        public string? SharedFrameworksRoot { get; init; }

        /// <summary>
        /// The in-mesh WARNING debt this tree currently carries — the two shrink-only ratchets'
        /// baseline. Default <see cref="WarningBaseline.ObserveOnly"/>: measure, report, enforce
        /// nothing, and SAY SO in the log.
        ///
        /// <para>🚨 In-mesh C# is the only C# in the fleet that no <c>-warnaserror</c> build ever
        /// sees, and until this existed the bake did not look at its warnings at all — the emit
        /// collected them and <c>NodeSetCompiler</c> dropped the list on the floor. That is why the
        /// missing XML doc comments accumulated behind a green verdict. The RUNTIME compile stays
        /// lenient and always will: <c>EmitPipeline.CreateCompilationOptions</c> sets no
        /// <c>GeneralDiagnosticOption</c>, so a missing doc comment can never park a NodeType, refuse
        /// a pod's readiness and stall a rollout. The policy lives HERE, in the gate.</para>
        /// </summary>
        public WarningBaseline Warnings { get; init; } = WarningBaseline.ObserveOnly;

        /// <summary>
        /// How many NodeTypes compile at once — default one per core. Every compile is a pure
        /// function of the node set and the reference set, and the results are folded back in path
        /// order, so the bundles, the edge file, the warning inventory and the per-type log lines
        /// are the same at every value; <c>1</c> is the serial bake (see <see cref="BakeSchedule"/>).
        /// </summary>
        public int MaxParallel { get; init; } = Math.Max(1, Environment.ProcessorCount);

        /// <summary>
        /// The CROSS-RUN compile cache's directory (<see cref="CompileCache"/>,
        /// <c>Doc/Architecture/NodeTypeCompileCache</c>), or null for none — every NodeType
        /// compiles, exactly as before. With it, a compile whose inputs and reference SURFACES an
        /// earlier bake already compiled reuses those bytes; the bundles, the records and the log
        /// are the same either way, plus one line counting what was reused.
        /// </summary>
        public string? CompileCacheDirectory { get; init; }

        /// <summary>
        /// Directories of SEALED bundles (<c>compile --prebuilt</c>, MeshWeaver#8504) whose
        /// assemblies are adopted, per NodeType, wherever they were compiled from exactly this
        /// tree's inputs for this bake's framework identity — see <see cref="PrebuiltAdoption"/>.
        /// Empty (the default) compiles every type, exactly as before. Refused together with an
        /// ENFORCED <see cref="Warnings"/> baseline: an adopted type carries no warning measurement.
        /// </summary>
        public IReadOnlyList<string> PrebuiltDirectories { get; init; } = [];
    }

    /// <summary>One NodeType's outcome.</summary>
    /// <param name="NodePath">The NodeType's mesh path.</param>
    /// <param name="Package">The package it belongs to.</param>
    /// <param name="Error">The failure, or null when it compiled.</param>
    /// <param name="MatchedSourcePaths">The Code nodes the compile consumed (empty on failure).</param>
    public sealed record TypeResult(
        string NodePath,
        string Package,
        string? Error,
        ImmutableArray<string> MatchedSourcePaths)
    {
        /// <summary>
        /// The <c>@@</c>-include targets the compile pulled in — Code nodes NO source query
        /// matched, so they are deliberately absent from <see cref="MatchedSourcePaths"/> and from
        /// the bundle's <c>sourceVersions</c>, while being inside both the emitted bytes and the
        /// source fingerprint (#2948). Reported so a reader (and
        /// <c>BakeEquivalenceTest</c>) can see that the include actually resolved rather than
        /// assuming it from an equal hash.
        /// </summary>
        public ImmutableArray<string> ResolvedIncludePaths { get; init; } = [];

        /// <summary>
        /// The warnings this type's compile produced — structured and uncapped, empty on failure
        /// (a compile that threw produced no verdict about warnings either). The bake folds these
        /// across every type into one <see cref="WarningInventory"/>.
        /// </summary>
        public ImmutableArray<CompileWarning> Warnings { get; init; } = [];

        /// <summary>
        /// The forward dependency edges Roslyn read off this type's compile
        /// (<c>Doc/Architecture/DependencyGraph</c>), or null when the type failed. Written to
        /// <see cref="DependencyEdgesFile.FileName"/> beside the bundles so a build step with no
        /// mesh — CI selection above all — can read the graph. An init-only property for the arity
        /// reason <see cref="Warnings"/> records.
        /// </summary>
        public DependencyEdgeSet? DependencyEdges { get; init; }

        /// <summary>True when the type produced bytes.</summary>
        public bool Success => Error is null;
    }

    /// <summary>The whole bake's outcome.</summary>
    /// <param name="FrameworkIdentity">The identity every bundle is keyed to.</param>
    /// <param name="Types">Per-NodeType results, ordinal by path.</param>
    /// <param name="Bundles">The bundle files written, ordinal by path.</param>
    /// <param name="FatalError">A failure that stopped the bake before it produced a verdict.</param>
    public sealed record Report(
        string FrameworkIdentity,
        ImmutableArray<TypeResult> Types,
        ImmutableArray<string> Bundles,
        string? FatalError = null)
    {
        /// <summary>
        /// What this bake measured about its NodeTypes' warnings, folded — the inventory the
        /// report line is derived from and the ratchets are evaluated against.
        ///
        /// <para>🚨 An init-only PROPERTY, not a primary-constructor parameter: a defaulted
        /// parameter changes a public record's ctor ARITY, which
        /// <c>scripts/check-record-signatures.py</c> refuses as a binary break.</para>
        /// </summary>
        public WarningInventory Warnings { get; init; } = WarningInventory.Empty;

        /// <summary>
        /// The two warning ratchets' verdicts, in report order. Empty on a bake that stopped
        /// before it compiled anything.
        /// </summary>
        public ImmutableArray<WarningRatchet> WarningRatchets { get; init; } = [];

        /// <summary>
        /// True when no ratchet carries a NEW or STALE entry — vacuously true in observe-only
        /// mode, which is exactly why the report line says WHICH mode it ran in.
        /// </summary>
        public bool WarningsAccepted => WarningRatchets.All(r => r.Success);

        /// <summary>Process exit code: 0 only when nothing failed. 🚨 A warning ratchet can turn a
        /// green bake RED; it can never turn a red bake green.</summary>
        public int ExitCode =>
            FatalError is null && Types.All(t => t.Success) && WarningsAccepted ? 0 : 1;
    }

    /// <summary>The file beside the bundles naming the framework identity — same name and same
    /// contract as the mesh-driven bake's, because CI reads it either way.</summary>
    public const string FrameworkMvidFile = BakeOutput.FrameworkMvidFile;

    /// <summary>Runs the bake. Synchronous — this is a build step at a console boundary, and this
    /// is its ONE wait on the pipeline <see cref="Bake"/> composes.</summary>
    /// <param name="options">What to bake, and where to.</param>
    public static Report Run(Options options) => Bake(options).Wait();

    /// <summary>
    /// The bake as a cold pipeline: load the tree, resolve the host, then compile every NodeType
    /// through <see cref="BakeSchedule"/> — in parallel up to <see cref="Options.MaxParallel"/>,
    /// each type after the types it is ordered behind — and fold the results back in path order.
    /// </summary>
    /// <param name="options">What to bake, and where to.</param>
    public static IObservable<Report> Bake(Options options)
    {
        ArgumentNullException.ThrowIfNull(options);
        // Cold end to end: the snapshot is read per SUBSCRIPTION, so each subscription bakes the
        // tree as it is when it subscribes — never one read when the pipeline was composed.
        return Observable.Defer(() => BakeOnSubscribe(options));
    }

    /// <summary>
    /// The DEPENDENCY ORDER of the bake's work items: one item per path, and every definition the
    /// tree carries for that path contributes — a path carried twice is compiled twice inside its
    /// one item, so each compile's dependencies must have finished before it starts.
    /// </summary>
    /// <param name="byPath">Each path's definitions, in tree order.</param>
    internal static ImmutableDictionary<string, ImmutableArray<string>> ScheduleOf(
        IEnumerable<ImmutableArray<(string Path, NodeTypeDefinition? Definition)>> byPath) =>
        BakeSchedule.BuildAfter(byPath.SelectMany(g => g));

    private static IObservable<Report> BakeOnSubscribe(Options options)
    {
        // The identity a report carries when the bake stops BEFORE its host is resolved — this
        // process's own, the only one known at that point. Every bundle is keyed to the HOST's.
        var processIdentity = PrebuiltAssemblySeeder.LiveFrameworkMvid;
        if (options.AppDirectory is not null && options.SharedFrameworksRoot is null)
            return Observable.Return(new Report(processIdentity, [], [],
                "AppDirectory was given without SharedFrameworksRoot — the platform host's shared "
                + "frameworks are part of its reference set and are never inferred from the running "
                + "runtime (pass --shared-frameworks <dotnet root>/shared)."));
        if (options.PrebuiltDirectories.Count > 0 && options.Warnings.Enforced)
            return Observable.Return(new Report(processIdentity, [], [],
                "PrebuiltDirectories was given with an ENFORCED warning baseline — an adopted sealed "
                + "assembly carries no warning measurement, so its baseline entries would read as stale "
                + "(compiled clean). Adopt prebuilts only in an observe-only bake (no --warning-baseline)."));

        RepoSnapshot snapshot;
        try
        {
            snapshot = LocalNodeRepo.LoadSync(options.RepoRoot);
        }
        catch (Exception ex)
        {
            return Observable.Return(new Report(processIdentity, [], [],
                $"{ex.GetType().Name}: {ex.Message}"));
        }
        return Observable.Defer(() => LocalNodeRepo.DiscoverPackages(snapshot))
            .LastAsync()
            .Select(packages => (Packages: packages, Error: (string?)null))
            .Catch((Exception ex) => Observable.Return(
                (Packages: (IReadOnlyList<PackageManifest>)[], Error: (string?)$"{ex.GetType().Name}: {ex.Message}")))
            .SelectMany(loaded => loaded.Error is { } error
                ? Observable.Return(new Report(processIdentity, [], [], error))
                : BakePackages(options, processIdentity, snapshot, loaded.Packages));
    }

    private static IObservable<Report> BakePackages(
        Options options, string processIdentity, RepoSnapshot snapshot, IReadOnlyList<PackageManifest> packages)
    {
        if (packages.Count == 0)
            return Observable.Return(new Report(processIdentity, [], [],
                $"No node-repo packages (top-level folders with an index.json root) found under "
                + $"'{Path.GetFullPath(options.RepoRoot)}'."));

        // 🚨 ONE node set across EVERY package. A `shared=@Other/Lib/Source` query crosses package
        // boundaries and the runtime resolves it against the whole mesh; a per-package set would
        // resolve it to nothing and compile a short set that looks like the author's bug (#1218).
        // 🚨 A file that will not materialise is REPORTED, not fatal — because the RUNTIME skips it
        // too. `PackageInstaller` logs "No parser for node-repo file X; skipped" and installs the
        // rest, so a bake that refused here would resolve a SMALLER tree than the mesh and the two
        // producers would disagree — the equivalence break this change exists to prevent, just in
        // the opposite direction. (Measured on samples/Graph/Data: the mesh drops 62 of PensionFund's
        // 72 files and gates 0 NodeTypes there, because those files carry a UTF-8 BOM. This bake
        // drops exactly the same ones — it just says so.)
        //
        // Loud is the point. Every skip is printed and counted, so "the bake shipped less than the
        // tree holds" is visible in the log instead of being a silent shortfall.
        var skipped = new List<string>();
        var treeNodes = TreeNodeLoader.Load(
            snapshot, packages, (path, reason) => skipped.Add($"{path}: {reason}"));
        foreach (var skip in skipped)
            options.Output.WriteLine($"bake: skipped (not a materialisable node) {skip}");
        if (skipped.Count > 0)
            options.Output.WriteLine(
                $"bake: {skipped.Count} file(s) skipped — the runtime's importer skips these too; "
                + "a NodeType among them is a CONTENT defect, not a bake failure");

        var nodeSet = NodeSet.Create(treeNodes.Select(t => t.Node));

        // 🚨 The bake compiles against the SAME reference set a portal does — the TPA baseline PLUS
        // this deployment's installed modules. No mesh here, but "no mesh" never meant "no modules":
        // a module published into modules/<name>/ is by construction absent from
        // TRUSTED_PLATFORM_ASSEMBLIES, so a bake using the bare Default set cannot see ONE module
        // type, while a portal — which composes them — compiles the very same content fine.
        //
        // That asymmetry hides itself. The gate's compile-check stands up a mesh and therefore
        // composes modules, so it goes GREEN; only publish-bake goes red, which reads as a bake
        // infrastructure failure rather than as a missing reference. It shipped exactly that way
        // when the AI engine left the content surface (#2276): Store/Installer's `AiSettings` calls
        // stopped resolving HERE and nowhere else, five Store NodeTypes went RED, no bundle was
        // sealed for the new framework identity, and every install then correctly declined to
        // self-update onto an image whose content had no bake (#2563) — a fleet held back by a
        // reference list, with nothing in the failure naming a reference.
        // 🚨 A module that cannot be composed is a REFUSAL, not a crash (MeshWeaver.Plugins#2116).
        // It used to escape to Program's last-resort handler, which prints
        // `mw-plugin-test: FATAL — <exception.ToString()>` and exits 70 — a .NET stack where every
        // other bake refusal (no packages, a host with no identity, two producers of one assembly
        // name) is a sentence naming the argument, printed as `compile: FATAL — …` with exit 1.
        // LoadExternalModules wraps EVERY failure, so this catch is total over its contract.
        IReadOnlyList<InstalledModuleAssembly> modules;
        try
        {
            modules = LoadExternalModules(options);
        }
        catch (InvalidOperationException refusal)
        {
            return Observable.Return(new Report(processIdentity, [], [], refusal.Message));
        }
        // 🚨 …and against the PLATFORM HOST's assemblies, not this process's (#3022). The tester
        // image's /app is a strict SUBSET of the portal's (measured on rc9.ci.7534: 88 vs 219
        // assemblies, 21 MeshWeaver.* only in the portal — Maps, AI, Indexing, the Blazor and
        // hosting halves), so a bake taking its reference set from the process it runs in cannot
        // see what every portal compiles against, and reports the gap as CONTENT errors on source
        // nobody changed. With --app the reference set, the identity the bundles are keyed to and
        // the environment the dependency records are computed against all come from ONE directory,
        // and a host this process cannot honestly bake for is refused by name — see BakeHost.
        // (Modules resolve FIRST inside the id resolver and by exact-build MVID, so the record a
        // consumer checks names the same build it will bind — the second half of #2563.)
        var (host, hostProblem) = options.AppDirectory is null
            ? BakeHost.ShippedByHostProblem(
                  AppContext.BaseDirectory, FrameworkBuildIdentity.ProcessSurfacePairs, modules) is { } twoProducers
                ? ((BakeHost?)null, (string?)twoProducers)
                : ((BakeHost?)BakeHost.InProcess(modules), (string?)null)
            : BakeHost.ResolveDirectory(options.AppDirectory, options.SharedFrameworksRoot!, modules);
        if (host is null)
            return Observable.Return(new Report(processIdentity, [], [], hostProblem));
        options.Output.WriteLine(
            $"bake: {treeNodes.Length} node(s) from {packages.Count} package(s); "
            + $"framework={host.FrameworkIdentity}");
        options.Output.WriteLine($"bake: {host.Description}");
        if (host.Note is { } note)
            options.Output.WriteLine($"bake: ⚠ {note}");

        // 🚨 The NuGet resolver is WIRED, not omitted. `#r "nuget:…"` is a compile input like any
        // other — samples/Graph/Data/MathDemo/Matrix declares `#r "nuget:MathNet.Numerics, 5.0.0"` —
        // and a bake without a resolver simply cannot build those types. That showed up as the ONE
        // divergence across the whole samples tree (23 of 24 NodeTypes agreed; MathDemo/Matrix was
        // the miss), which is exactly the class of shortfall this issue is about: a bake that
        // quietly produces less than the runtime would. NuGetAssemblyResolver needs nothing from a
        // mesh — a logger, its pools and an optional cache — so there was never a reason to leave it
        // out. There is no mesh in this process, so the bake owns the pool registry a mesh would:
        // the resolver gets the same bounded Http and PackageCache lanes it gets in a portal, and
        // both are disposed with the bake.
        // Both are disposed, and the work directory removed, once the pipeline below has
        // terminated — on completion, on error and on unsubscription alike — AND every compile it
        // started has returned. Disposing the cascade does not interrupt a compile already running
        // on the pool, so cleanup at termination alone could dispose the resolver under a running
        // compile or delete the directory it is writing into (BakeLifetime). Termination cancels
        // the compiles cooperatively, and no compile starts after it.
        var ioPools = new IoPoolRegistry();
        var nugetResolver = new NuGetAssemblyResolver(
            options.LoggerFactory?.CreateLogger<NuGetAssemblyResolver>()
            ?? NullLogger<NuGetAssemblyResolver>.Instance,
            ioPools);

        var workDirectory = Path.Combine(
            Path.GetTempPath(), $"mw-compiler-bake-{Environment.ProcessId}-{Guid.NewGuid():N}");
        var cancellation = new CancellationTokenSource();
        var lifetime = new BakeLifetime(cancellation, () =>
        {
            nugetResolver.Dispose();
            ioPools.Dispose();
            cancellation.Dispose();
            try
            {
                if (Directory.Exists(workDirectory))
                    Directory.Delete(workDirectory, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temp directory costs disk, never correctness.
            }
        });
        return Observable.Defer(() => BakeAll(
                options, treeNodes, nodeSet, packages, snapshot, host, workDirectory, nugetResolver, lifetime))
            .Finally(lifetime.Terminate);
    }

    /// <summary>
    /// Ties the bake's shared resources to the compiles that use them. A compile
    /// <see cref="TryEnter">enters</see> before it touches the resolver or the work directory and
    /// <see cref="Exit">exits</see> when it returns; <see cref="Terminate"/> (the pipeline ended)
    /// cancels the running compiles and refuses new ones. The cleanup runs ONCE, when the pipeline
    /// has terminated and no compile is inside — whichever of the two happens last runs it.
    /// The count and the termination flag live in ONE word, so "nobody inside and terminated" is
    /// read by a single atomic operation — the result of the decrement itself. Reading the flag
    /// after a separate decrement would let a stale zero clean up under a compile that entered
    /// in between, or under a <c>Cancel()</c> still running.
    /// </summary>
    internal sealed class BakeLifetime(CancellationTokenSource cancellation, Action cleanup, Action? afterExitDecrement = null)
    {
        private const int TerminatedBit = 1 << 30;
        private int state; // TerminatedBit | number of users inside
        private int cleaned;

        /// <summary>Cancelled when the pipeline terminates.</summary>
        public CancellationToken Token { get; } = cancellation.Token;

        /// <summary>Enters a compile; false once the pipeline has terminated (nothing was entered).</summary>
        public bool TryEnter()
        {
            if ((Interlocked.Increment(ref state) & TerminatedBit) == 0)
                return true;
            Exit();
            return false;
        }

        /// <summary>Leaves a compile entered by <see cref="TryEnter"/>.</summary>
        public void Exit()
        {
            var after = Interlocked.Decrement(ref state);
            afterExitDecrement?.Invoke();
            if (after == TerminatedBit)
                Clean();
        }

        /// <summary>
        /// Runs <paramref name="body"/> entered: the shared resources outlive it even when the
        /// pipeline terminates while it runs. Throws <see cref="OperationCanceledException"/>
        /// (nothing run) once the pipeline has terminated.
        /// </summary>
        public T Run<T>(Func<T> body)
        {
            if (!TryEnter())
                throw new OperationCanceledException(Token);
            try
            {
                return body();
            }
            finally
            {
                Exit();
            }
        }

        /// <summary>
        /// The pipeline terminated: cancel what runs, refuse what would start. Termination itself
        /// counts as one user until <c>Cancel()</c> has returned, so a last compile leaving in
        /// between cannot run the cleanup — which disposes the cancellation source — under it.
        /// </summary>
        public void Terminate()
        {
            Interlocked.Increment(ref state);
            if ((Interlocked.Or(ref state, TerminatedBit) & TerminatedBit) != 0)
            {
                Exit();
                return;
            }
            try
            {
                cancellation.Cancel();
            }
            finally
            {
                Exit();
            }
        }

        private void Clean()
        {
            if (Interlocked.Exchange(ref cleaned, 1) == 0)
                cleanup();
        }
    }

    /// <summary>
    /// The compiler's NuGet hook is synchronous by contract (<c>NodeSetCompiler.Compile</c>
    /// takes a plain delegate), and the resolver is genuinely async, so this is the ONE place the
    /// bake lane blocks on it. Shared with the build verb so the production blocking-bridge
    /// inventory keeps counting exactly one site, here.
    /// </summary>
    internal static Func<IReadOnlyList<NuGetPackageReference>, CancellationToken, IReadOnlyList<string>>
        BlockingNuGetResolution(INuGetAssemblyResolver resolver) =>
        (refs, ct) => resolver
            .ResolveAsync(refs, targetFramework: null, ct)
            .GetAwaiter().GetResult()
            .AssemblyPaths;

    /// <summary>
    /// Loads the module entry assemblies the same way a mesh installs them —
    /// <see cref="Assembly.LoadFrom(string)"/>, so they land in the Default ALC, file-backed, and
    /// expose a <c>Location</c> the compiler can turn into a Roslyn <c>MetadataReference</c>.
    ///
    /// <para>🚨 A module that will not load is FATAL, never skipped. Skipping would produce the
    /// precise failure this whole change exists to remove: a bake that silently compiled without a
    /// module's types, reported the resulting misses as CONTENT errors, and named nothing about a
    /// reference. Loud here, once, beats five red NodeTypes and a fleet that will not roll.</para>
    ///
    /// <para>🚨 …and a module that will not COMPOSE is fatal by the same rule and with the same
    /// sentence. The doc above was attached to the wrong member for as long as it existed, which
    /// is a fair summary of how far the rule reached: the translation covered
    /// <see cref="Assembly.LoadFrom(string)"/> and stopped there, while the rest of the
    /// composition — the name, the MVID, the version stamp — ran unattributed further down the
    /// call chain (MeshWeaver.Plugins#2116).</para>
    /// </summary>
    internal static IReadOnlyList<InstalledModuleAssembly> LoadExternalModules(Options options)
    {
        var paths = options.ModuleAssemblyPaths;
        if (paths.Count == 0)
            return [];
        var loaded = new List<InstalledModuleAssembly>(paths.Count);
        foreach (var path in paths)
        {
            InstalledModuleAssembly module;
            string composed;
            try
            {
                var assembly = Assembly.LoadFrom(Path.GetFullPath(path));
                module = new InstalledModuleAssembly(assembly);
                // 🚨 The module's whole IDENTITY is materialised HERE, inside the per-module unit,
                // and not left to the first caller that happens to read it (MeshWeaver.Plugins#2116).
                // `Version` used to be read much later — in ModuleVersionsOf, under BakeHost — and
                // when the read threw, the failure escaped to Program's last-resort handler as
                // `mw-plugin-test: FATAL — <reflection stack>`: no module name, no path, nothing
                // saying WHICH --module argument caused it. Composing one module is one unit of
                // work, so a failure anywhere in it names that unit.
                composed =
                    $"bake: module {assembly.GetName().Name} mvid={module.Mvid:N} "
                    + $"version={module.Version ?? "unstamped"} "
                    + $"package={module.PackageVersion ?? "unstamped"} — composed into the reference set";
            }
            // 🚨 Catch EVERYTHING, deliberately. This was `when (ex is IOException or
            // BadImageFormatException)`, which named the argument for the two shapes
            // `Assembly.LoadFrom` throws and let every other shape through untranslated — and the
            // shape that actually reached a caller was neither of them. A filter here is not an
            // exemption for the rest; it is a message that covers the failures somebody already
            // thought of. Nothing is swallowed: the cause rides as InnerException and the run
            // still fails.
            catch (Exception ex)
            {
                // 🚨 Name BOTH provenances, because this list carries both and they have opposite
                // fixes: an image-shipped module missing is a broken image build, while a mounted
                // one missing is a bad path. Blaming `--module` for the first would be this PR's
                // own bug in miniature — an error naming the wrong cause. Mirrors the gate's
                // message (PluginGateRunner) so the two lanes explain a missing module alike.
                throw new InvalidOperationException(
                    $"bake: module '{path}' could not be composed — {ex.GetType().Name}: "
                    + $"{ex.Message}. Modules this image "
                    + "ships come from the MeshModulesPublish closure lane in "
                    + "MeshWeaver.PluginTester.csproj; modules passed with --module must exist at "
                    + "the absolute path given, with their dependencies beside them (mount them "
                    + "into the container). A bake whose "
                    + "modules are missing would resolve fewer types than the portal that consumes "
                    + "its bundles.", ex);
            }
            loaded.Add(module);
            options.Output.WriteLine(composed);
        }
        return loaded;
    }

    /// <summary>Installed module simple name → implementation MVID ("N"). Deliberately the same
    /// projection the mesh makes (<c>NodeTypeCompilationHelpers.ModuleMvidsOf</c>): producer and
    /// consumer have to compute one id for one build, or every bundle is declined.</summary>
    internal static IReadOnlyDictionary<string, string> ModuleMvidsOf(
        IReadOnlyList<InstalledModuleAssembly> modules)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var module in modules)
        {
            var name = module.Assembly.GetName().Name;
            if (!string.IsNullOrEmpty(name))
                map[name] = module.Mvid.ToString("N");
        }
        return map;
    }

    /// <summary>
    /// Installed module simple name → its ORDERED build version (#3934), for the resolver's
    /// <c>min:</c> floor ids. Deliberately the same projection the mesh makes
    /// (<c>NodeTypeCompilationHelpers.ModuleVersionsOf</c>), reading the same
    /// <see cref="InstalledModuleAssembly.Version"/> — a producer that derived the floor
    /// differently would stamp a value no consumer computes, and every bundle would be declined
    /// for a reason nobody could name.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> ModuleVersionsOf(
        IReadOnlyList<InstalledModuleAssembly> modules)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var module in modules)
        {
            var name = module.Assembly.GetName().Name;
            if (!string.IsNullOrEmpty(name) && module.Version is { Length: > 0 } version)
                map[name] = version;
        }
        return map;
    }

    /// <summary>The bake host's floor resolver over <paramref name="modules"/> — the exact shape
    /// <c>NodeTypeCompilationHelpers.DependencyIdResolverOf</c> builds on a live mesh.</summary>
    internal static Func<string, string?> ModuleVersionResolverOf(
        IReadOnlyList<InstalledModuleAssembly> modules)
    {
        var versions = ModuleVersionsOf(modules);
        return name => versions.TryGetValue(name, out var version) ? version : null;
    }

    /// <summary>The bake host's PACKAGE-version resolver over <paramref name="modules"/> — the
    /// same projection <c>NodeTypeCompilationHelpers.ModulePackageVersionsOf</c> makes on a live
    /// mesh, reading the same <see cref="InstalledModuleAssembly.PackageVersion"/>, so the
    /// <c>pkg:</c> floor a bake records is the value every portal computes.</summary>
    internal static Func<string, string?> ModulePackageVersionResolverOf(
        IReadOnlyList<InstalledModuleAssembly> modules)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var module in modules)
        {
            var name = module.Assembly.GetName().Name;
            if (!string.IsNullOrEmpty(name) && module.PackageVersion is { Length: > 0 } version)
                map[name] = version;
        }
        return name => map.TryGetValue(name, out var version) ? version : null;
    }

    private static IObservable<Report> BakeAll(
        Options options,
        ImmutableArray<TreeNodeLoader.TreeNode> treeNodes,
        NodeSet nodeSet,
        IReadOnlyList<PackageManifest> packages,
        RepoSnapshot snapshot,
        BakeHost host,
        string workDirectory,
        INuGetAssemblyResolver nugetResolver,
        BakeLifetime lifetime)
    {
        var frameworkIdentity = host.FrameworkIdentity;
        var idOf = host.IdOf;
        var toolchainId = host.ToolchainId;
        var references = host.References;
        // ONE generator ledger for the bake, so a second, different build of a source generator is
        // refused naming BOTH NodeTypes, whichever parallel worker compiles first (#7444).
        var generatorLedger = new SourceGeneratorLedger();
        // 🚨 Built on the FIRST reference-shaped failure only (metadata reads over the whole
        // reference set), and never on the success path. A CS0234/CS0246 that the reference set
        // explains is named as a REFERENCE-SET gap in the verdict itself — the thing four RED
        // NodeTypes never said while a whole release wave waited behind them (#3022).
        // Compiles run concurrently now, so the first reference-shaped failure on ANY of them
        // builds it, once, and every other one reads that instance.
        var attribution = new Lazy<ReferenceGapAttribution>(
            () => ReferenceGapAttribution.Create(references, host.AppDirectory),
            LazyThreadSafetyMode.ExecutionAndPublication);

        // The cross-run compile cache, keyed once per bake over the reference set's surfaces. A
        // cache that cannot be opened is SAID and compiles everything — never a different verdict.
        CompileCache? cache = null;
        if (options.CompileCacheDirectory is { Length: > 0 } cacheDirectory)
        {
            cache = CompileCache.Open(cacheDirectory, references, host.ModuleAssemblyPaths, out var cacheProblem);
            options.Output.WriteLine(cache is null
                ? $"bake: compile cache '{cacheDirectory}' NOT used — {cacheProblem}; every NodeType compiles"
                : $"bake: compile cache '{cacheDirectory}' — reference surfaces {cache.ReferenceKey[..16]}");
        }

        // The SEALED assemblies this bake may adopt per NodeType instead of compiling (#8504). An
        // unreadable directory or bundle is SAID and offers nothing — every type it would have
        // covered compiles, never a different verdict.
        PrebuiltAdoption? prebuilt = null;
        if (options.PrebuiltDirectories.Count > 0)
        {
            prebuilt = PrebuiltAdoption.Open(options.PrebuiltDirectories, out var prebuiltProblems);
            foreach (var problem in prebuiltProblems)
                options.Output.WriteLine($"bake: prebuilt: {problem}");
            options.Output.WriteLine(
                $"bake: prebuilt: {prebuilt.Offered} sealed NodeType assembl(ies) offered by "
                + $"{prebuilt.Bundles} bundle(s) in {options.PrebuiltDirectories.Count} director(ies)");
        }
        var packagePrefixes = packages.ToImmutableDictionary(
            p => p.Id, p => (p.SourceFolder ?? p.Id) + "/", StringComparer.Ordinal);

        var compilable = treeNodes
            .Where(t => t.Node.Content is NodeTypeDefinition)
            .OrderBy(t => t.Node.Path, StringComparer.Ordinal)
            .ToList();
        // One cascade id per PATH. A path the tree carries twice is compiled twice, in tree order,
        // inside its one work item — exactly what the serial loop did — so the denominator cannot
        // shrink by deduplication.
        var byPath = compilable
            .GroupBy(t => t.Node.Path, StringComparer.Ordinal)
            .ToImmutableDictionary(g => g.Key, g => g.ToImmutableArray(), StringComparer.Ordinal);
        var buildAfter = ScheduleOf(byPath.Values
            .Select(g => g.Select(t => (t.Node.Path, t.Node.Content as NodeTypeDefinition)).ToImmutableArray()));

        // 🚨 A compile never WRITES the console. It carries its lines back in its outcome and the
        // fold below prints them in path order, so the log of a parallel bake is the serial bake's
        // log line for line, whatever order the compiles finished in.
        TypeOutcome? CompileOne(TreeNodeLoader.TreeNode candidate)
        {
            // The pipeline ended (an unsubscription): start nothing that would touch the resolver
            // or the work directory after their cleanup could have run.
            return lifetime.Run(() => CompileEntered(candidate));
        }

        TypeOutcome? CompileEntered(TreeNodeLoader.TreeNode candidate)
        {
            var log = ImmutableArray.CreateBuilder<string>();
            var definition = (NodeTypeDefinition)candidate.Node.Content!;
            var resolution = nodeSet.ResolveSources(
                definition.Sources, definition.Tests, candidate.Node.Path);

            // A type with neither a configuration lambda nor any source has nothing to compile —
            // the same "Compiles" predicate the gate applies.
            //
            // 🚨 ESTABLISHED is a precondition of that judgement, not part of it. An unestablished
            // resolution means the bake could not evaluate one of the type's source queries — it
            // does NOT mean the type has no sources, and collapsing the two would be a
            // skip-trapdoor of exactly the shape CI forbids: a source-only type whose query this
            // evaluator cannot answer would vanish from the bake with no bundle entry, no RED and
            // no line anywhere saying a type was dropped. So an unestablished resolution falls
            // THROUGH to Compile, which throws SourceDiscoveryUnavailableException and lands in the
            // catch below as a failed type — loud, named, and non-zero exit.
            if (resolution.IsEstablished
                && resolution.Sources.IsEmpty
                && string.IsNullOrWhiteSpace(definition.Configuration))
                return null;

            try
            {
                // 🚨 A directory of its OWN per compile attempt. The sanitized name is not
                // unique — `Ctrl/A_B` and `Ctrl/A/B` both sanitize to `Ctrl_A_B`, and a
                // case-only pair collides on a case-insensitive file system — and the bundle
                // entry reads its bytes back from this path later, so a shared directory hands
                // one type the other's DLL, and two parallel compiles overwrite each other.
                var compileDirectory = Path.Combine(workDirectory, Guid.NewGuid().ToString("N"),
                    CodeConventions.SanitizeNodeName(candidate.Node.Path));
                // The cross-run cache: the same inputs the compile below resolves first, keyed
                // before anything compiles. A NuGet-bearing type is never cached (its resolution
                // is network state), and a miss falls through to the unchanged compile.
                string? cacheKey = null;
                NodeSetCompiler.CompiledNode? reused = null;
                // 🚨 ADOPT FIRST (#8504): a sealed assembly compiled from exactly these inputs for
                // this identity is taken as sealed — the comparison a mesh makes before it adopts a
                // bundle, plus the definition file the fingerprint does not cover.
                NodeSetCompiler.CompileInputs? resolvedInputs = null;
                if (prebuilt is not null)
                {
                    resolvedInputs = NodeSetCompiler.ResolveInputs(
                        nodeSet, candidate.Node, definition.Sources, definition.Tests,
                        definition.Configuration, definition.ContentCollections, options.Logger);
                    var prefix = packagePrefixes.GetValueOrDefault(candidate.Package, candidate.Package + "/");
                    var definitionPath = Path.Combine(options.RepoRoot, candidate.RelativePath);
                    reused = candidate.RelativePath.StartsWith(prefix, StringComparison.Ordinal)
                             && File.Exists(definitionPath)
                        ? prebuilt.TryAdopt(
                            candidate.Node.Path, resolvedInputs,
                            NodeTypeSourceFingerprint.Compute(
                                resolution.Sources, candidate.Node.Path, resolvedInputs.ResolvedIncludes, options.Logger),
                            File.ReadAllBytes(definitionPath), candidate.RelativePath[prefix.Length..],
                            frameworkIdentity, idOf, toolchainId, compileDirectory)
                        : prebuilt.Decline(PrebuiltAdoption.Reasons.DefinitionDiffers);
                }
                if (reused is null && cache is not null)
                {
                    var inputs = resolvedInputs ?? NodeSetCompiler.ResolveInputs(
                        nodeSet, candidate.Node, definition.Sources, definition.Tests,
                        definition.Configuration, definition.ContentCollections, options.Logger);
                    if (inputs.NuGetReferences.Length > 0)
                        cache.CountUncacheable();
                    else
                    {
                        var digest = NodeSetCompiler.GeneratedInputDigestOf(inputs, []);
                        cacheKey = cache.KeyOf(inputs, digest);
                        reused = cache.TryRead(cacheKey, inputs, digest, idOf, toolchainId, compileDirectory);
                    }
                }
                var compiled = reused ?? NodeSetCompiler.CompileWithGeneratorLedger(
                    nodeSet, candidate.Node, definition.Sources, definition.Tests,
                    definition.Configuration, definition.ContentCollections,
                    references, idOf, toolchainId,
                    compileDirectory,
                    // The ONE Task bridge in the bake, at a console build step — never on a hub
                    // scheduler. NuGet restore is genuine network IO with no reactive surface;
                    // the runtime bridges it through the IoPool for the same reason.
                    resolveNuGet: BlockingNuGetResolution(nugetResolver),
                    logger: options.Logger,
                    moduleAssemblyPaths: host.ModuleAssemblyPaths,
                    generatorLedger: generatorLedger,
                    ct: lifetime.Token);
                // Reached only when the compile RETURNED: a failed compile throws (CompilationException
                // and friends) into the catch below, so only successful compiles are ever stored.
                if (reused is null && cacheKey is not null && cache is not null)
                    cache.Store(cacheKey, compiled);

                // 🚨 The RAW resolved set, not the post-filter compile set — the mesh-driven bake
                // writes `NodeTypeDefinition.CompiledSources`, which DiscoverSourceVersionSnapshot
                // folds over the snapshot BEFORE CollectCompileSources drops executable cells and
                // blank files. Keeping the same semantics is what makes the two producers'
                // manifests comparable, and it is what the bake-equivalence test asserts on.
                //
                // The VALUES are 0, deliberately. The mesh stamps MeshNode.LastModified.UtcTicks,
                // which for a freshly imported tree is the INSTALL clock — not reproducible, not
                // derivable from git, and read by nobody: BundleReader skips the property and
                // PrebuiltAssemblySeeder re-stamps CompiledSources from the CONSUMER's own
                // CurrentSourceVersions on adopt. The key set is the provenance; the ticks were
                // never information.
                var sourceVersions = resolution.Sources
                    .Select(n => n.Path)
                    .ToImmutableSortedDictionary(p => p, _ => 0L, StringComparer.Ordinal);
                var entry = new BundleWriter.AssemblyEntry(
                    compiled.NodePath,
                    () => File.OpenRead(compiled.DllPath),
                    compiled.PdbPath is null ? null : () => File.OpenRead(compiled.PdbPath),
                    sourceVersions,
                    compiled.Dependencies)
                {
                    // 🚨 #2813 — the CONTENT fingerprint of the sources this compile consumed.
                    // `sourceVersions` above is provenance a reader SKIPS (its values are zeros);
                    // this is the value the consumer's adoption is decided on, and it is taken over
                    // the same RAW resolved set for the same reason: NodeTypeSourceFingerprint
                    // applies the shaping fold, so the bake and the runtime cannot fork on which
                    // files count.
                    //
                    // 🚨 #2948 — plus the `@@`-include closure, handed straight back by the compile
                    // that just substituted it (CompileInputs.ResolvedIncludes). No second walk, no
                    // second read, and no `.Wait()` at this synchronous build-step boundary.
                    SourceFingerprint = NodeTypeSourceFingerprint.Compute(
                        resolution.Sources, candidate.Node.Path,
                        compiled.Inputs.ResolvedIncludes, options.Logger),
                    // #4280 — WHICH includes, beside the query-resolved key set above, so the
                    // consumer can tell an include still landing from a source that moved.
                    SourceIncludes = NodeTypeSourceFingerprint.IncludePathsOf(compiled.Inputs.ResolvedIncludes),
                    // The edges this compile read, carried in the bundle so an ADOPTING mesh (which
                    // compiles nothing) can write them for the build it serves
                    // (Doc/Architecture/DependencyGraph → adopted prebuilts).
                    DependencyEdges = compiled.DependencyEdges is { } edges
                        ? DependencyEdgesFile.ToBundleJson(edges, options.SourceSha ?? snapshot.CommitSha)
                        : null,
                };

                var result = new TypeResult(
                    compiled.NodePath, candidate.Package, null, compiled.Inputs.MatchedSourcePaths)
                {
                    ResolvedIncludePaths = [.. compiled.Inputs.ResolvedIncludes.Keys],
                    // 🚨 Carried, not printed. One line per warning per compile is what makes a
                    // bake log unreadable — a shared source's one missing doc comment arrives once
                    // per NodeType that includes it. They are folded across the whole bake below.
                    Warnings = compiled.Warnings,
                    DependencyEdges = compiled.DependencyEdges,
                };
                // One line per compiled type only under MW_LOG_LEVEL (GateVerbosity): a full bake
                // is ~1,100 of them, and the verdict is the per-package `bake: … → N assembly(ies)`
                // line plus every FAILED type, which are printed regardless.
                if (GateVerbosity.Verbose)
                    log.Add(
                        $"   ok  {compiled.NodePath} "
                        + $"[{compiled.Inputs.MatchedSourcePaths.Length} source(s), "
                        + $"{compiled.Dependencies.Count} dependency record entr(ies)]");
                return new TypeOutcome(result, candidate.Package, entry, log.ToImmutable());
            }
            // 🚨 A FAILING TYPE FAILS THAT TYPE — never the whole bake. The catch used to name
            // exactly two exception types, and anything else escaped BakeAll, unwound past the
            // bundle writer and killed the run: `mw-plugin-test: FATAL — …`, exit 70, zero bundles
            // written for the packages that compiled perfectly.
            //
            // Measured on samples/Graph/Data: `FatalProtocolException: The local source
            // 'dist/packages' doesn't exist` out of the NuGet resolver — a host-configuration
            // fault on ONE type with a `#r "nuget:"` directive — discarded a bake in which 23 of
            // 24 NodeTypes had already compiled. The mesh-driven producer contains exactly this
            // per type (the type settles at CompilationStatus.Error and the gate's ratchet decides
            // what that is worth), so an escaping exception here is also an EQUIVALENCE break: the
            // two producers must fail the same way, or a known-debt entry that the gate tolerates
            // becomes a total bake failure.
            //
            // Cancellation still propagates: it is the caller's decision to stop, not a verdict
            // about this type.
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var gap = ReferenceGapAttribution.MayExplain(ex.Message)
                    ? attribution.Value.Explain(ex.Message)
                    : null;
                log.Add($"   RED {candidate.Node.Path}");
                log.Add(ex.Message);
                // DIAGNOSTICS ONLY (Systemorph/MeshWeaver#9387): the failing type's verdict, its Error text,
                // the exit code and every classification are untouched. The line above is the exception's
                // MESSAGE and nothing else - for a NullReferenceException that names no stage and no frame,
                // so which line dereferenced null could not be read from any CI log. A CompilationException
                // (Roslyn's own diagnostics) is already a complete message and stays as short as it was;
                // anything else - and any exception that wraps a cause - also logs its stack, each exception
                // of the chain under its own header line.
                if (ex is not global::MeshWeaver.Compiler.CompilationException || ex.InnerException is not null)
                    for (Exception? failure = ex; failure is not null; failure = failure.InnerException)
                    {
                        log.Add($"   stack of {failure.GetType().Name}:");
                        foreach (var frame in (failure.StackTrace ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                            log.Add(frame.TrimEnd('\r'));
                    }
                if (gap is not null)
                    log.Add($"   {gap}");
                return new TypeOutcome(
                    new TypeResult(
                        candidate.Node.Path, candidate.Package,
                        $"{ex.GetType().Name}: {ex.Message}" + (gap is null ? string.Empty : $"\n   {gap}"),
                        []),
                    candidate.Package, null, log.ToImmutable());
            }
        }

        var wall = System.Diagnostics.Stopwatch.StartNew();
        return BakeSchedule.Run(
                byPath.Keys.ToImmutableArray(),
                buildAfter,
                path => byPath[path].Select(CompileOne).OfType<TypeOutcome>().ToImmutableArray(),
                options.MaxParallel)
            // The fold writes the bundles, which read the compiled DLL/PDB files out of the work
            // directory lazily — so it is entered too, and an unsubscription during it cannot
            // delete that directory under a bundle being written.
            .Select(settled => lifetime.Run(() => Fold(
                options, packages, snapshot, host, settled, wall.Elapsed, cache, prebuilt)));
    }

    /// <summary>One attempted compile: its verdict, its bundle entry when it produced bytes, and
    /// the lines it would have printed — printed by <see cref="Fold"/>, in path order.</summary>
    private sealed record TypeOutcome(
        TypeResult Result, string Package, BundleWriter.AssemblyEntry? Entry, ImmutableArray<string> Log);

    /// <summary>How many types <see cref="SlowestLine"/> names.</summary>
    internal const int SlowestCount = 5;

    /// <summary>
    /// The line that names where the compile work went. The total above it says a bake is slow, never
    /// why: one method that takes ten seconds to bind, in a source file twenty types share, looked like
    /// twenty slow types until each was timed by hand (#8504). Ties are broken by path. Pure.
    /// </summary>
    internal static string SlowestLine(IEnumerable<(string Path, TimeSpan Work)> compiles) =>
        "bake: slowest: " + string.Join(", ", compiles
            .OrderByDescending(c => c.Work)
            .ThenBy(c => c.Path, StringComparer.Ordinal)
            .Take(SlowestCount)
            .Select(c => FormattableString.Invariant($"{c.Path} {c.Work.TotalSeconds:F1} s")));

    /// <summary>
    /// Folds the settled compiles back into the serial bake's shape — results, bundle entries and
    /// log lines in ordinal path order — then writes the bundles, the edge file and the warning
    /// verdict exactly as before.
    /// </summary>
    private static Report Fold(
        Options options,
        IReadOnlyList<PackageManifest> packages,
        RepoSnapshot snapshot,
        BakeHost host,
        ImmutableArray<Cascade.NodeResult<ImmutableArray<TypeOutcome>>> settled,
        TimeSpan wall,
        CompileCache? cache = null,
        PrebuiltAdoption? prebuilt = null)
    {
        var frameworkIdentity = host.FrameworkIdentity;
        var results = ImmutableArray.CreateBuilder<TypeResult>();
        var entriesByPackage = new Dictionary<string, List<BundleWriter.AssemblyEntry>>(StringComparer.Ordinal);
        // The cascade emits its results ordinal by id — the order the serial loop visited them.
        foreach (var node in settled.OrderBy(n => n.Id, StringComparer.Ordinal))
        {
            // Every type reports green to the cascade (BakeSchedule), and CompileOne turns every
            // failure but cancellation into its own verdict — so a non-green node here is a
            // cancellation or a defect in the fold, and either stops the bake rather than
            // dropping a type from it.
            if (node.Outcome != Cascade.NodeOutcome.Green)
                throw new InvalidOperationException(
                    $"bake: compiling '{node.Id}' did not settle ({node.Outcome}): {node.Error ?? node.BlockedBy}");
            foreach (var outcome in node.Result)
            {
                foreach (var line in outcome.Log)
                    options.Output.WriteLine(line);
                results.Add(outcome.Result);
                if (outcome.Entry is { } entry)
                {
                    if (!entriesByPackage.TryGetValue(outcome.Package, out var entries))
                        entriesByPackage[outcome.Package] = entries = [];
                    entries.Add(entry);
                }
            }
        }
        var work = settled.Aggregate(TimeSpan.Zero, (sum, n) => sum + n.Work);
        options.Output.WriteLine(
            $"bake: compiled {results.Count} NodeType(s) in {wall.TotalSeconds:F1} s wall "
            + $"({work.TotalSeconds:F1} s of compile work, max-parallel={options.MaxParallel})");
        options.Output.WriteLine(SlowestLine(settled.Select(n => (n.Id, n.Work))));
        if (cache is not null)
        {
            var pruned = cache.Prune(DateTimeOffset.UtcNow);
            // The denominator is printed with the count: "0 reused" over 0 cacheable compiles and
            // over 123 are two different sentences.
            options.Output.WriteLine(
                $"bake: compile cache: {cache.Hits} of {cache.Hits + cache.Misses} cacheable NodeType "
                + $"compile(s) reused, {cache.Misses} compiled ({cache.Damaged} damaged entr(ies) ignored), "
                + $"{cache.Stored} stored, {cache.Uncacheable} not cacheable (NuGet references)"
                + (pruned is { } removed ? $", {removed} unused entr(ies) pruned" : string.Empty));
        }

        if (prebuilt is not null)
            options.Output.WriteLine(prebuilt.Summary());

        var bundles = WriteBundles(
            options, packages, snapshot, frameworkIdentity, entriesByPackage, host.Surface);

        // The graph's build-process transport (Doc/Architecture/DependencyGraph → Where it runs):
        // every type this bake ATTEMPTED is in the file — with its edge set when it compiled, in
        // `failed` when it did not — so a reader tells "no edges" from "never extracted".
        var attempted = results.ToImmutable();
        var edgesFile = DependencyEdgesFile.Write(
            options.OutputDirectory, frameworkIdentity, options.SourceSha ?? snapshot.CommitSha, attempted);
        options.Output.WriteLine(
            $"bake: dependency edges for {attempted.Count(t => t.DependencyEdges is not null)} type(s), "
            + $"{attempted.Count(t => t.DependencyEdges is null)} without → {edgesFile}");

        // 🚨 THE WARNING STANDARD, applied where it belongs — in the GATE, never in the compiler
        // options. Every type that COMPILED contributes, including the ones that compiled clean:
        // "compiled and produced no CS1591" is what makes a baseline entry stale, so a type with an
        // empty list is a measurement, not an absence.
        var inventory = WarningInventory.Of(results
            .Where(t => t.Success)
            .Select(t => (t.NodePath, t.Warnings)));
        var ratchets = WarningReportWriter.Evaluate(inventory, options.Warnings);
        WarningReportWriter.Write(options.Output, inventory, options.Warnings, ratchets);

        return new Report(frameworkIdentity, results.ToImmutable(), bundles)
        {
            Warnings = inventory,
            WarningRatchets = [.. ratchets],
        };
    }

    /// <summary>
    /// Writes the bundles, the identity file and — when <paramref name="surface"/> is given — the
    /// host's <see cref="BakeOutput.PlatformSurfaceFile"/> (#3651) into the output directory.
    /// </summary>
    /// <param name="options">Where to, and provenance.</param>
    /// <param name="packages">The packages baked.</param>
    /// <param name="snapshot">The tree the bake ran over.</param>
    /// <param name="frameworkIdentity">The HOST's identity every bundle is keyed to.</param>
    /// <param name="entriesByPackage">The compiled assemblies, per package.</param>
    /// <param name="surface">The host's type surface (<see cref="BakeHost.Surface"/>), or null for
    /// a caller that has no host in hand.</param>
    internal static ImmutableArray<string> WriteBundles(
        Options options,
        IReadOnlyList<PackageManifest> packages,
        RepoSnapshot snapshot,
        string frameworkIdentity,
        Dictionary<string, List<BundleWriter.AssemblyEntry>> entriesByPackage,
        Func<ModulePlatformSurface>? surface = null)
    {
        Directory.CreateDirectory(options.OutputDirectory);
        var manifestsById = packages.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var sourceSha = options.SourceSha ?? snapshot.CommitSha;
        var written = ImmutableArray.CreateBuilder<string>();

        foreach (var (packageId, entries) in entriesByPackage.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (entries.Count == 0)
                continue;
            manifestsById.TryGetValue(packageId, out var manifest);
            var bundlePath = Path.Combine(options.OutputDirectory, SafeFileName(packageId) + ".zip");
            // Same producer rule as BakeOutput: a bundle ships the package it was compiled from,
            // or it cannot be installed as an upstream — see BakeOutput.NodeDefinitionsOf.
            var content = BakeOutput.NodeDefinitionsOf(snapshot, manifest, packageId);
            using (var file = File.Create(bundlePath))
                BundleWriter.Write(
                    file,
                    packageId,
                    // The SemVer before the content hash — same rule and reason as BakeOutput.
                    manifest?.ReleasedVersion ?? manifest?.Version ?? manifest?.ModuleVersion,
                    frameworkIdentity,
                    [.. entries.OrderBy(e => e.NodePath, StringComparer.Ordinal)],
                    sourceSha,
                    content,
                    sourceIncluded: true,
                    // The bytes' platform FLOOR — this image's build (policy
                    // platform-backwards-compatibility). A portal on an OLDER build declines them.
                    producerPlatformVersion: PrebuiltAssemblySeeder.LivePlatformVersion);
            written.Add(bundlePath);
            options.Output.WriteLine(
                $"bake: {packageId} → {entries.Count} assembly(ies) + {content.Count} node file(s) → {bundlePath}");
        }

        File.WriteAllText(
            Path.Combine(options.OutputDirectory, FrameworkMvidFile), frameworkIdentity);
        // 🚨 The HOST's surface, not this process's (#3651): with --app the bake is addressed to a
        // platform this process is not, and the surface must describe what THAT platform binds a
        // module to. BakeHost resolved both from the same directory.
        if (surface is not null)
            BakeOutput.WritePlatformSurface(options.OutputDirectory, frameworkIdentity, surface());
        options.Output.WriteLine(
            $"bake: framework={frameworkIdentity} source={sourceSha} "
            + $"packages={written.Count} assemblies={entriesByPackage.Values.Sum(e => e.Count)} "
            + (surface is null ? string.Empty : $"surface={BakeOutput.PlatformSurfaceFile} ")
            + $"→ {options.OutputDirectory}");
        return written.ToImmutable();
    }

    /// <summary>Identical to the mesh-driven bake's: package ids are folder names, bundle FILE
    /// names must be safe on every filesystem the artifact travels through.</summary>
    private static string SafeFileName(string packageId)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(packageId.Select(c => invalid.Contains(c) ? '-' : c).ToArray());
    }
}
