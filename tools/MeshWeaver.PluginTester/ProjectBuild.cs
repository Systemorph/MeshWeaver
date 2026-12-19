using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Reactive.Linq;
using System.Text;
using MeshWeaver.Compiler;
using MeshWeaver.Data;
using MeshWeaver.Plugin.Packaging;
using MeshWeaver.PluginTester.Extensibility;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.PluginTester;

/// <summary>
/// <c>mw-plugin-test build-project &lt;csproj|dir&gt;</c> — compile a .NET project with NO dotnet
/// SDK and NO NuGet restore, against the assemblies of the container this process runs in
/// (maintainer, 2026-08-30: <i>"the platform builds dll completely without any external dotnet kit
/// or nuget"</i>).
///
/// <para><b>Three parts, each with one job.</b> <see cref="ProjectFile"/> evaluates the
/// <c>.csproj</c> without MSBuild and fails loudly on anything it cannot reproduce;
/// <see cref="ContainerReferenceSet"/> reads <c>/app</c> and the image's own <c>.deps.json</c> and
/// fails closed on anything partial; this type sequences the <c>ProjectReference</c> graph, runs
/// Roslyn through the platform's own <see cref="EmitPipeline"/>, and streams every diagnostic into
/// an <see cref="ActivityLog"/> as it is produced.</para>
///
/// <para>🚨 <b>It configures its OWN Roslyn options and touches no shared ones.</b>
/// <c>EmitPipeline.CreateCompilationOptions</c> feeds
/// <c>GeneratedInputIdentity.OptionsFingerprint</c>, which is part of every cached NodeType
/// assembly's key: changing it would invalidate every cached assembly on every mesh. A project
/// build needs different options (the project's nullable setting, its NoWarn, its
/// warnings-as-errors), so it builds them here and shares only the EMIT.</para>
///
/// <para><b>The diagnostic standard is the SDK's.</b> Nullable reference analysis is on when the
/// project says so, and <see cref="DocumentationMode.Diagnose"/> is on ALWAYS — an unresolvable
/// <c>cref</c> (CS1574), an ambiguous one (CS0419) and malformed doc XML (CS1570) are real defects,
/// and a builder that cannot see them is not reproducing the build the SDK would have produced.
/// Warnings fail the run by default; <c>--allow-warnings</c> is the deliberate opt-out.</para>
///
/// <para>🔴 <b>The emitted assembly carries the SDK's IDENTITY.</b> <c>GenerateAssemblyInfo</c> is a
/// TARGET, and this builder runs no targets — so before <see cref="ProjectFile.AssemblyInfo"/>
/// existed every assembly it produced was <c>AssemblyVersion=0.0.0.0</c> while the fleet binds
/// <c>3.0.0.0</c>. Nothing went red: the compile was green and the failure would have surfaced in
/// another repo, at runtime, as a missing-file error. The identity is now EVALUATED from the
/// project (<c>AssemblyVersion</c>/<c>FileVersion</c>/<c>Version</c>/<c>InformationalVersion</c>
/// and the descriptive attributes, plus <c>InternalsVisibleTo</c>, <c>AssemblyMetadata</c> and
/// <c>AssemblyAttribute</c> items) and synthesized into the compilation as one more source
/// document, exactly as the SDK's generated <c>&lt;Project&gt;.AssemblyInfo.cs</c> is one more
/// Compile item.</para>
///
/// <para><b>Two things it deliberately does not reproduce, both named rather than hidden.</b>
/// (1) <c>$(SourceRevisionId)</c>: the SDK reads the commit from git and appends <c>+&lt;sha&gt;</c>
/// to <c>InformationalVersion</c>; there is no git here, so the suffix is absent and every build
/// SAYS so — pass <c>-p:SourceRevisionId=&lt;sha&gt;</c> for exact parity.
/// (2) <c>TargetFrameworkAttribute</c>: written by a DIFFERENT target
/// (<c>GenerateTargetFrameworkMonikerAttribute</c>), with its own switches and its own
/// <c>TargetPlatform</c>/<c>SupportedOSPlatform</c> companions for a platform-suffixed TFM that
/// this evaluator cannot compute. Emitting half of that set would be worse than the gap, so the gap
/// is written down here instead. Everything else was compared attribute-for-attribute against a
/// real <c>dotnet build</c> of <c>MeshWeaver.Plugins/src/MeshWeaver.Speech.Contract</c> and
/// matches.</para>
///
/// <para><b>Reactive.</b> The graph is sequenced by <see cref="Cascade"/> — the same dependency
/// cascade <c>mw-plugin-test build</c> runs on: every project observes its dependencies' result
/// streams and starts when the last one lands green, a cycle is refused by name before anything
/// runs, and the compile itself executes on the cascade's scheduler rather than on the caller's
/// thread. The one <c>Task</c> bridge in this tool stays where it already is — the console
/// boundary in <c>Program.cs</c>.</para>
/// </summary>
public static class ProjectBuild
{
    /// <summary>The CLI verb.</summary>
    public const string Verb = "build-project";

    /// <summary>Options for one project build.</summary>
    public sealed record Options
    {
        /// <summary>
        /// The <c>.csproj</c> entries to build (each may be a directory holding exactly one) — ONE
        /// graph, one Roslyn workspace, however many roots: "just collect all under scope in
        /// global process and discontinue any local build" (maintainer, 2026-09-01). Every entry
        /// must share one source root; two trees are two builds.
        /// </summary>
        public required IReadOnlyList<string> EntryProjects { get; init; }

        /// <summary>Where the emitted assemblies land; a temp directory when null.</summary>
        public string? OutputDirectory { get; init; }

        /// <summary>The container's assembly directory — <c>/app</c> in every MeshWeaver image.</summary>
        public string AppDirectory { get; init; } = ContainerReferenceSet.DefaultAppDirectory;

        /// <summary>Directories of ADDITIONAL libraries — additional to the platform — that the
        /// container does not carry. The only sanctioned way to satisfy a <c>PackageReference</c>
        /// the image does not supply.</summary>
        public IReadOnlyList<string> ExtraReferenceDirectories { get; init; } = [];

        /// <summary>False (the default) fails the build on any warning the project did not suppress.</summary>
        public bool AllowWarnings { get; init; }

        /// <summary>
        /// Per-item narration (resource names, per-package resolutions). OFF by default — "ci
        /// should be silent, only warn / error" plus the basic progress verdicts (maintainer,
        /// 2026-09-01); the detail returns with <c>--verbose</c> when a name mismatch or a
        /// resolution question actually needs it.
        /// </summary>
        public bool Verbose { get; init; }

        /// <summary>The <c>--accept</c> tokens acknowledging constructs the evaluator cannot reproduce.</summary>
        public IReadOnlyList<string> Accept { get; init; } = [];

        /// <summary>
        /// Global properties — MSBuild's <c>-p:Name=Value</c>. They win over anything the project
        /// files set unconditionally, and they are how a caller supplies the identity inputs this
        /// builder cannot compute for itself: <c>PlatformVersion</c>, <c>Version</c>, and above all
        /// <c>SourceRevisionId</c> (the SDK gets it from git; there is no git here).
        /// </summary>
        public IReadOnlyDictionary<string, string> Properties { get; init; } =
            ImmutableDictionary<string, string>.Empty;

        /// <summary>
        /// Assemblies (or directories of them) to load Roslyn <c>[Generator]</c> source generators
        /// from. 🚨 A MeshWeaver image ships the RUNTIME, and the SDK's built-in generators
        /// (<c>GeneratedRegex</c>, <c>LoggerMessage</c>, <c>JsonSerializable</c>) live in the SDK, so
        /// a project using one cannot build here unless its generator is supplied. Nothing is
        /// guessed: with no generator the compile reports the SDK error and this builder names the
        /// generator that did not run.
        /// </summary>
        public IReadOnlyList<string> GeneratorPaths { get; init; } = [];

        /// <summary>
        /// The BUILD EXTENSIONS to compile with (<c>--extensions</c>). Empty means the standard search
        /// — <c>build-extensions/*/</c> beside this builder, then under <see cref="AppDirectory"/> —
        /// which is where the image build lays them; named directories REPLACE that search
        /// (<see cref="BuildExtensions"/>).
        /// </summary>
        public IReadOnlyList<string> ExtensionDirectories { get; init; } = [];

        /// <summary>
        /// Values for the options the loaded extensions declare (<see cref="IBuildExtension.OptionNames"/>),
        /// keyed without the leading <c>--</c> — e.g. <c>razor-generators</c>, where the Razor
        /// extension looks for its generator. An option no loaded extension declares is a refusal.
        /// </summary>
        public IReadOnlyDictionary<string, string> ExtensionOptions { get; init; } =
            ImmutableDictionary<string, string>.Empty;

        /// <summary>
        /// The extensions this run loaded — set by the run itself from <see cref="ExtensionDirectories"/>.
        /// </summary>
        public ImmutableArray<LoadedBuildExtension> LoadedExtensions { get; init; } = [];

        /// <summary>
        /// The module-libraries shelf to resolve additional packages from. Null means the standard
        /// search (<c>module-libs/</c> beside this builder, then under <see cref="AppDirectory"/>),
        /// which is the shelf the image ships. A module repository that publishes its own shelf
        /// names it here, and it REPLACES the search (<see cref="ModuleLibrariesShelf.Locate"/>).
        /// </summary>
        public string? ModuleLibrariesDirectory { get; init; }

        /// <summary>Concurrency cap across independent projects.</summary>
        public int MaxParallel { get; init; } = Math.Max(1, Environment.ProcessorCount);

        /// <summary>
        /// Read each green project's USED assembly references (<c>Compilation.GetUsedAssemblyReferences()</c>)
        /// and write the in-tree ones as forward edges to <see cref="DependencyEdgesFile.FileName"/> in
        /// the output directory (<c>Doc/Architecture/DependencyGraph</c> → <i>Where it runs</i>). Off
        /// by default: the call binds every method body a second time (the emit's body pass is not
        /// reused), and its cost is measured per project and printed as a phase.
        /// </summary>
        public bool DependencyEdges { get; init; }

        /// <summary>Where the secondary, human rendering goes.</summary>
        public TextWriter Output { get; init; } = Console.Out;

        /// <summary>
        /// The PRIMARY sink: every progress line and every diagnostic arrives here the moment it is
        /// produced. The console is a rendering of this stream, not the other way round.
        /// </summary>
        public IObserver<LogMessage>? Log { get; init; }

        /// <summary>Overrides the process's TPA list; for tests that have no container.</summary>
        public string? TrustedPlatformAssemblies { get; init; }

        /// <summary>
        /// Directories of PREBUILT sibling-module assemblies (<c>--prebuilt</c>). An in-root
        /// <c>ProjectReference</c> whose assembly name is found here resolves to that DLL instead
        /// of being rebuilt from source — the maintainer's "we don't need to rebuild the mesh"
        /// (2026-08-31): a dependent module's job consumed ~3 minutes re-compiling MeshWeaver.AI
        /// that the SAME RUN's floor job had already built, per dependent. Prebuilt assemblies are
        /// references only: they never ride the dependent's bundle (they ship as their OWN
        /// bundles), and the platform binding-identity check covers them like every reference.
        /// </summary>
        public IReadOnlyList<string> PrebuiltDirectories { get; init; } = [];

        /// <summary>
        /// Stamp every emitted assembly with the IMAGE's own binding identity: <c>AssemblyVersion</c>
        /// and <c>FileVersion</c> become immutable globals set to
        /// <see cref="ContainerReferenceSet.PlatformAssemblyVersion"/> unless the caller passed them
        /// in <see cref="Properties"/>, which still wins. A module built inside a platform image loads
        /// into that image's process and is bound BY its assemblies, so any other identity is a runtime
        /// <c>FileNotFoundException</c> (MeshWeaver#143) — which is why the pack lane's postcondition
        /// refuses drift outright. Off by default, so the SDK-parity semantics of the evaluator (an
        /// explicit <c>AssemblyVersion</c> in the project wins, else the SDK's derivation) stay
        /// measurable; the lane turns it on.
        /// <para>Why the builder and not the project file: the evaluator runs no MSBuild property
        /// functions, so a module repository cannot DERIVE its identity from the platform in its
        /// props — MeshWeaver.Plugins tried, and every module came out <c>1.0.0.0</c> — while a literal
        /// there is right for exactly one platform and wrong the day the line moves (3.0.0 → 3.1.0
        /// reddened every image build in the fleet). The image knows its own identity; nothing else
        /// has to.</para>
        /// </summary>
        public bool BindToImage { get; init; }

        /// <summary>
        /// Image assemblies whose copy in the container is SUPERSEDED for this run: this
        /// repository's source now defines types they still contain, so referencing them would
        /// import a second definition of a type being compiled here (CS0436).
        ///
        /// <para>🚨 <b>An exclusion, not a preference.</b> The shadow set
        /// (<see cref="Graph.ShadowedAssemblyNames"/>) subtracts only what this run builds FROM
        /// SOURCE, and membership is reachability-driven through <c>ProjectReference</c> edges. So
        /// when a type MOVES OUT of an image-shipped assembly into a module in the same repository,
        /// the very edge that would have shadowed the stale copy is the edge the move deletes — the
        /// shadow set structurally cannot see it, in the one case that needs it. This input is how a
        /// caller says so explicitly.</para>
        ///
        /// <para><b>Declared, never inferred.</b> Resolving such a collision automatically in favour
        /// of the source would mask a genuine two-producers-of-one-assembly defect, which is exactly
        /// what <c>BakeHost.ShippedByHostProblem</c> (#3175) exists to make RED.</para>
        ///
        /// <para>No check asserts that the compile needs nothing else from a dropped assembly: the
        /// compiler already answers that with <c>CS0246</c>/<c>CS0234</c> naming the missing type,
        /// which is a positive, specific signal. Do not add a redundant one.</para>
        ///
        /// <para><b>An entry cannot outlive its reason.</b> Once the pin moves onto an image built
        /// AFTER the move, that image's copy no longer defines the conflicting types — but the
        /// assembly still exists, so the "not carried by the image" refusal above never fires.
        /// <see cref="SupersededEntryStaleness"/> closes that (#3223): the entry is refused, by name,
        /// when the image's copy defines none of the type names this REPOSITORY's source declares.
        /// The comparison is deliberately against the whole source tree rather than this run's
        /// selection — a narrowed lane compiles a subset, and the module owning the moved type is
        /// usually not in it.</para>
        /// </summary>
        public IReadOnlyList<string> SupersededImageAssemblies { get; init; } = [];

        /// <summary>
        /// The PLATFORM image's <c>shared/</c> frameworks root — required whenever
        /// <see cref="AppDirectory"/> comes from a different image than the one running this
        /// builder (see <see cref="ContainerReferenceSet.Read"/>). Null = the running runtime's.
        /// </summary>
        public string? SharedFrameworksRoot { get; init; }
    }

    /// <summary>One project's build.</summary>
    /// <param name="ProjectPath">The <c>.csproj</c>.</param>
    /// <param name="AssemblyName">The assembly it emits.</param>
    /// <param name="Elapsed">Wall time for this project alone.</param>
    /// <param name="SourceCount">How many <c>.cs</c> files went in.</param>
    /// <param name="Errors">Error-severity diagnostics.</param>
    /// <param name="Warnings">Warning-severity diagnostics that survived <c>NoWarn</c>.</param>
    /// <param name="AssemblyPath">The emitted DLL, when the emit succeeded.</param>
    /// <param name="UnresolvedPackages">Packages neither the container nor <c>--extra-refs</c> supplies.</param>
    /// <param name="Failure">Why the project is red, when it is.</param>
    public sealed record ProjectResult(
        string ProjectPath,
        string AssemblyName,
        TimeSpan Elapsed,
        int SourceCount,
        int Errors,
        int Warnings,
        string? AssemblyPath,
        ImmutableArray<string> UnresolvedPackages,
        string? Failure)
    {
        /// <summary>
        /// How many documents the build extensions' generators produced (the Razor extension: one per
        /// <c>.razor</c>/<c>.cshtml</c> file).
        ///
        /// <para>🚨 An <c>init</c> PROPERTY, not a primary-constructor parameter. Adding a
        /// parameter — even with a default — REPLACES the record's constructor signature, and
        /// <c>scripts/check-record-signatures.py</c> refuses that for exactly the reason it should:
        /// every assembly compiled against the old arity calls a constructor that no longer
        /// exists.</para>
        /// </summary>
        public int ExtensionGeneratedSources { get; init; }

        /// <summary>
        /// How many managed resources were embedded in the emitted assembly.
        ///
        /// <para>🚨 An <c>init</c> PROPERTY, not a primary-constructor parameter — adding a
        /// parameter REPLACES the record's signature, and every assembly compiled against the old
        /// arity would call a constructor that no longer exists
        /// (<c>scripts/check-record-signatures.py</c>).</para>
        /// </summary>
        public int ResourceCount { get; init; }

        /// <summary>
        /// The non-framework assemblies this project's own <c>PackageReference</c>s pull in — what
        /// must RIDE a bundle built from it (<see cref="PrivateClosure"/>).
        ///
        /// <para>Carried on the result rather than written during the compile because a bundle's
        /// closure is the union over its whole IN-TREE graph: a module-owned sibling rides the
        /// bundle, so the sibling's private dependencies have to ride with it. The union is taken
        /// once, after the cascade, where the graph is at hand.</para>
        ///
        /// <para>🚨 An <c>init</c> PROPERTY, not a primary-constructor parameter — adding a
        /// parameter REPLACES the record's signature
        /// (<c>scripts/check-record-signatures.py</c>).</para>
        /// </summary>
        public ImmutableArray<PrivateClosure.Ride> Rides { get; init; } = [];

        /// <summary>
        /// The LOADABLE NATIVE payloads this project's own <c>PackageReference</c>s pull in
        /// (#4126) — carried, unioned and laid out exactly like <see cref="Rides"/>, but under
        /// <c>runtimes/&lt;rid&gt;/native/</c> rather than flat, because that is where the module
        /// loader probes.
        ///
        /// <para>🚨 An <c>init</c> PROPERTY, for the same reason.</para>
        /// </summary>
        public ImmutableArray<PrivateClosure.NativeRide> NativeRides { get; init; } = [];

        /// <summary>
        /// The simple names of the assemblies this project's compilation USED, when
        /// <see cref="Options.DependencyEdges"/> asked for them (empty otherwise). An <c>init</c>
        /// PROPERTY, for the arity reason <see cref="ExtensionGeneratedSources"/> records.
        /// </summary>
        public ImmutableArray<string> UsedReferences { get; init; } = [];

        /// <summary>What reading <see cref="UsedReferences"/> cost — the measurement the dependency
        /// graph's design asked for before the call is turned on in a lane.</summary>
        public TimeSpan UsedReferencesElapsed { get; init; }

        /// <summary>
        /// The project's PLATFORM, PACKAGE and DYNAMIC edges (everything but the in-tree Module
        /// edges <see cref="WriteDependencyEdges"/> derives from <see cref="UsedReferences"/>),
        /// when <see cref="Options.DependencyEdges"/> asked for them. An <c>init</c> PROPERTY,
        /// for the arity reason <see cref="ExtensionGeneratedSources"/> records.
        /// </summary>
        public ImmutableArray<MeshWeaver.Mesh.DependencyEdge> OtherEdges { get; init; } = [];

        /// <summary>Compiled, emitted, and within the warning policy.</summary>
        public bool IsGreen => Failure is null && AssemblyPath is not null;
    }

    /// <summary>The whole run.</summary>
    /// <param name="AppDirectory">The container directory the reference set came from.</param>
    /// <param name="PlatformAssemblyVersion">The binding identity every platform assembly carries.</param>
    /// <param name="Projects">Every project's outcome, in id order.</param>
    /// <param name="Wall">Total wall time.</param>
    /// <param name="Activity">The activity log every diagnostic was streamed into.</param>
    /// <param name="FatalError">Set when the run could not be attempted at all.</param>
    public sealed record Report(
        string AppDirectory,
        string PlatformAssemblyVersion,
        ImmutableArray<Cascade.NodeResult<ProjectResult>> Projects,
        TimeSpan Wall,
        ActivityLog Activity,
        string? FatalError = null)
    {
        /// <summary>0 green, 1 any red or blocked, 70 fatal.</summary>
        public int ExitCode =>
            FatalError is not null ? 70
            : Projects.IsEmpty ? 70
            : Projects.All(p => p.IsGreen) ? 0
            : 1;
    }

    /// <summary>
    /// Runs the build and emits the report exactly once.
    /// </summary>
    /// <param name="options">What to build and how.</param>
    /// <returns>A cold stream of the single report.</returns>
    public static IObservable<Report> Run(Options options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return Observable.Defer(() => RunCore(options))
            .Catch((Exception ex) => Observable.Return(new Report(
                options.AppDirectory, "unknown", [], TimeSpan.Zero,
                new ActivityLog(ActivityCategory.Compilation).Fail($"{ex.GetType().Name}: {ex.Message}"),
                $"{ex.GetType().Name}: {ex.Message}")));
    }

    /// <summary>
    /// The global property set with the image's binding identity added — see
    /// <see cref="Options.BindToImage"/>. A caller-supplied <c>AssemblyVersion</c> or
    /// <c>FileVersion</c> is left alone and said so, because a global that silently changes value
    /// is the defect globals exist to prevent.
    /// </summary>
    private static IReadOnlyDictionary<string, string> BoundToImage(
        IReadOnlyDictionary<string, string> properties, string platformAssemblyVersion, Sink sink)
    {
        var bound = new Dictionary<string, string>(properties, StringComparer.OrdinalIgnoreCase);
        var stamped = new List<string>(2);
        var kept = new List<string>(2);
        foreach (var name in new[] { "AssemblyVersion", "FileVersion" })
        {
            // Present-but-empty (`-p:AssemblyVersion=`) is NOT an override: the evaluator ignores an
            // empty value (`Length: > 0`) and would fall through to the SDK derivation, defeating the
            // flag in a way no log line would name. Only a value that would actually be used counts.
            if (bound.TryGetValue(name, out var explicitValue) && !string.IsNullOrWhiteSpace(explicitValue))
                kept.Add($"{name}={explicitValue}");
            else
            {
                bound[name] = platformAssemblyVersion;
                stamped.Add(name);
            }
        }
        if (stamped.Count > 0)
            sink.Info($"binding identity: {string.Join(" and ", stamped)} = {platformAssemblyVersion}, the image's own "
                + "(--bind-to-image; an immutable global, so a project's own value cannot drift from the process it loads into)");
        if (kept.Count > 0)
            sink.Info($"binding identity: caller-supplied {string.Join(", ", kept)} kept over the image's {platformAssemblyVersion}");
        return bound;
    }

    private static IObservable<Report> RunCore(Options options)
    {
        var wall = Stopwatch.StartNew();
        var sink = new Sink(options);

        ImmutableArray<string> entries;
        try
        {
            entries = [.. options.EntryProjects.Select(ResolveEntryProject)];
            if (entries.IsEmpty)
                throw new InvalidOperationException("no entry projects given — a build of nothing is a failure, never a silent success");
        }
        catch (Exception ex)
        {
            return Observable.Return(Fatal(options, sink, wall, "unknown", ex.Message));
        }

        ContainerReferenceSet container;
        try
        {
            container = ContainerReferenceSet.Read(
                options.AppDirectory, options.TrustedPlatformAssemblies, options.SharedFrameworksRoot);
        }
        catch (ContainerReferenceSet.UnreadableContainerException ex)
        {
            return Observable.Return(Fatal(options, sink, wall, "unknown", ex.Message));
        }

        sink.Info(
            $"reference set: {container.AssembliesByName.Count} assembl(y|ies) from {container.AppDirectory} "
            + $"+ the shared framework; {container.PackageVersions.Count} package version(s) from the image's "
            + $"deps.json; platform AssemblyVersion {container.PlatformAssemblyVersion}");

        sink.Info(UncarriedRefusalEnforcedLine);

        // The edges file is keyed by the SAME framework identity a bake writes — the host's
        // compatibility key, read off its MeshWeaver.Compiler.dll — never the binding version
        // (PlatformAssemblyVersion), which neither matches the bake's key nor distinguishes epochs.
        // Asked for and unresolvable is a refusal BEFORE anything is built: an edges file under a
        // made-up identity is one no reader could match.
        string? edgesIdentity = null;
        if (options.DependencyEdges)
        {
            var (identity, identityProblem) = FrameworkBuildIdentity.ResolveIdentityForDirectory(container.AppDirectory);
            if (identity is null)
                return Observable.Return(Fatal(options, sink, wall, container.PlatformAssemblyVersion,
                    $"--dependency-edges: the host at '{container.AppDirectory}' resolves no framework "
                    + $"compatibility key — {identityProblem}. The edges are keyed by the identity a bake "
                    + "writes; pass the platform image's /app (the directory holding "
                    + $"{FrameworkBuildIdentity.AnchorAssemblyName}.dll)."));
            edgesIdentity = identity;
        }

        ImmutableArray<LoadedBuildExtension> extensions;
        try
        {
            extensions = BuildExtensions.Load(options.ExtensionDirectories, options.AppDirectory);
        }
        catch (InvalidOperationException ex)
        {
            return Observable.Return(Fatal(options, sink, wall, container.PlatformAssemblyVersion, ex.Message));
        }
        var undeclared = options.ExtensionOptions.Keys
            .Where(k => !extensions.Any(e => e.Extension.OptionNames.Contains(k, StringComparer.OrdinalIgnoreCase)))
            .Order(StringComparer.Ordinal)
            .ToImmutableArray();
        if (!undeclared.IsEmpty)
            return Observable.Return(Fatal(options, sink, wall, container.PlatformAssemblyVersion,
                $"{string.Join(", ", undeclared.Select(k => "--" + k))} is not an option of build-project or of "
                + "any loaded build extension ("
                + (extensions.IsEmpty ? "none loaded" : string.Join(", ", extensions.Select(e => e.Extension.Name)))
                + "). An option nothing reads would build as if it had not been given."));
        sink.Info(extensions.IsEmpty
            ? "build extensions: none loaded — a project carrying a source kind only an extension compiles is refused by name"
            : "build extensions: " + string.Join(", ", extensions.Select(e => $"{e.Extension.Name} ({e.Directory})")));
        options = options with { LoadedExtensions = extensions };

        if (options.BindToImage)
        {
            options = options with { Properties = BoundToImage(options.Properties, container.PlatformAssemblyVersion, sink) };
        }

        Graph graph;
        try
        {
            graph = Graph.Discover(entries, container, options, sink);
        }
        catch (Exception ex) when (ex is ProjectFile.UnsupportedConstructException or InvalidOperationException)
        {
            return Observable.Return(Fatal(options, sink, wall, container.PlatformAssemblyVersion, ex.Message));
        }

        if (graph.Order.IsEmpty)
            return Observable.Return(Fatal(options, sink, wall, container.PlatformAssemblyVersion,
                "nothing to build. A run that compiles nothing is a failure, never a silent success."));

        try
        {
            graph = DropSupersededImageAssemblies(graph, container, options, sink);
        }
        catch (InvalidOperationException ex)
        {
            return Observable.Return(Fatal(options, sink, wall, container.PlatformAssemblyVersion, ex.Message));
        }

        var workRoot = options.OutputDirectory is { Length: > 0 } outDir
            ? Path.GetFullPath(outDir)
            : Path.Combine(Path.GetTempPath(), $"mw-build-project-{Environment.ProcessId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workRoot);

        sink.Info(
            $"building {graph.Order.Length} project(s) — "
            + string.Join(", ", graph.Order.Select(Path.GetFileNameWithoutExtension))
            + $"; output {workRoot}; warnings {(options.AllowWarnings ? "allowed" : "fail the build")}");

        var extraReferences = ResolveExtraReferences(options, sink);
        var generators = ResolveGenerators(options, sink);
        // ONE generator ledger for the run: every project loads the same --generators set, and a
        // second, different build of one is refused naming both projects (#7444).
        var generatorLedger = new SourceGeneratorLedger();
        ModuleLibrariesShelf? shelf;
        try
        {
            shelf = ModuleLibrariesShelf.Locate(options.ModuleLibrariesDirectory, container.AppDirectory);
        }
        catch (InvalidOperationException ex)
        {
            return Observable.Return(Fatal(options, sink, wall, container.PlatformAssemblyVersion, ex.Message));
        }
        if (shelf is not null)
            sink.Info($"module-libraries shelf: {shelf.PackageCount} package(s) from {shelf.Directory} "
                + "(an additional library resolves here and RIDES the bundle with its deps.json-derived closure)");

        // The SDK gives a dependent the whole transitive ProjectReference output set, not only
        // the assemblies on its first edge. Keep the cascade's DIRECT edges as the scheduler — a
        // direct dependency completing green proves its own dependencies completed green first —
        // while retaining every finished output for the compiler reference set. Northwind's
        // Application -> Model -> Domain chain is the production witness: Application names Domain
        // types, and a direct-only reference set made valid SDK source fail with CS0234/CS0246.
        var completedProjects = new ConcurrentDictionary<string, ProjectResult>(
            StringComparer.OrdinalIgnoreCase);
        return Cascade.Run<ProjectResult>(
                graph.Order,
                id => graph.DependenciesOf(id),
                (id, _) =>
                {
                    var dependencyResults = InTreeClosure(graph, id)
                        .Skip(1)
                        .Select(dependency => completedProjects.TryGetValue(dependency, out var result)
                            ? result
                            : throw new InvalidOperationException(
                                $"the dependency cascade started '{id}' before transitive dependency "
                                + $"'{dependency}' recorded its result"))
                        .ToArray();
                    var result = Compile(
                        graph.Models[id], graph, container, extraReferences, generators, generatorLedger, shelf, options, sink, workRoot,
                        dependencyResults);
                    completedProjects[id] = result;
                    return (result, result.IsGreen);
                },
                options.MaxParallel,
                // Target-directed build: the first failure ends the run ("when build fails =>
                // exit") — a red here dooms the job, so independents must not keep earning slots.
                stopOnFirstFailure: true)
            .Select(results =>
            {
                var report = new Report(
                    container.AppDirectory, container.PlatformAssemblyVersion, results, wall.Elapsed,
                    sink.Seal(results.All(r => r.IsGreen)));
                // Per-ENTRY closure manifests — the central-build contract. A shared workspace
                // output holds EVERY entry's assemblies side by side, so a consumer classifying
                // "what rides MY bundle" by globbing the output would ride every other module
                // (closure pollution). Each entry's manifest names exactly the assemblies its own
                // in-tree graph produced: the module itself first, its in-tree dependencies after.
                if (results.All(r => r.IsGreen))
                {
                    var byProject = results
                        .Where(r => r.Result is not null)
                        // 🚨 OrdinalIgnoreCase, like Graph.Models and the walk that produces the
                        // keys looked up here. An Ordinal lookup would silently MISS a reachable
                        // project whose path differs only in casing, and the symptom would be a
                        // bundle quietly short of part of its closure — the very failure this
                        // union exists to prevent.
                        .ToDictionary(r => r.Result!.ProjectPath, r => r.Result!, StringComparer.OrdinalIgnoreCase);
                    foreach (var entryPath in entries)
                    {
                        var reachableProjects = InTreeClosure(graph, entryPath);
                        var reachable = reachableProjects
                            .Select(path => graph.Models[path].AssemblyName)
                            .ToList();
                        File.WriteAllLines(
                            Path.Combine(workRoot, reachable[0] + ".closure.txt"), reachable);
                        // 🚨 THE PRIVATE CLOSURE IS A UNION OVER THE IN-TREE GRAPH, not just the
                        // entry's own packages. A module-owned sibling RIDES the bundle
                        // (MeshWeaver.Markdown.Collaboration rides MeshWeaver.AI's), so its own
                        // package dependencies have to ride with it or the bundle faults the first
                        // time the sibling touches one — the same shape as the entry's own missing
                        // closure, one hop further out. The SDK path got this for free: `dotnet
                        // publish` materializes the WHOLE project graph's package assets.
                        EmitPrivateClosure(
                            Path.Combine(workRoot, reachable[0]),
                            reachable[0],
                            [.. reachableProjects
                                .Where(byProject.ContainsKey)
                                .SelectMany(path => byProject[path].Rides)],
                            [.. reachableProjects
                                .Where(byProject.ContainsKey)
                                .SelectMany(path => byProject[path].NativeRides)],
                            sink);
                    }
                }
                if (options.DependencyEdges)
                {
                    var edgesFile = WriteDependencyEdges(
                        workRoot, edgesIdentity!, results, graph.PrebuiltReferences.Keys, graph.Models);
                    options.Output.WriteLine($"build-project: dependency edges → {edgesFile}");
                }
                Print(options.Output, report);
                return report;
            })
            // A cycle is thrown by the cascade BEFORE any work runs, naming the cycle. Turn it into
            // the same fatal report every other refusal produces rather than a stack trace.
            .Catch((InvalidOperationException ex) => Observable.Return(
                Fatal(options, sink, wall, container.PlatformAssemblyVersion, ex.Message)));
    }

    /// <summary>
    /// The workspace's forward edges: for every project that built, an edge to each IN-TREE project
    /// assembly its compilation used (<c>Kind = Module</c>); a project whose build did not produce an
    /// assembly is listed as failed. Platform and package assemblies are not edges — the same rule the
    /// NodeType extraction applies. A PREBUILT sibling (<c>--prebuilt</c>) is in-tree too: it is
    /// an eligible edge TARGET although this run did not compile it — so it gets no edge set of its
    /// own — because dropping it would hand the reader an incomplete edge set presented as complete.
    /// </summary>
    internal static string WriteDependencyEdges(
        string outputDirectory, string identity, IEnumerable<Cascade.NodeResult<ProjectResult>> results,
        IEnumerable<string> prebuiltSiblings,
        IReadOnlyDictionary<string, ProjectFile.Model>? models = null)
    {
        var built = results.Where(r => r.Result is not null).Select(r => r.Result!).ToList();
        var inTree = built.Select(r => r.AssemblyName)
            .Concat(prebuiltSiblings)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sets = built
            .Where(r => r.IsGreen)
            .Select(r => new MeshWeaver.Mesh.DependencyEdgeSet
            {
                Source = r.AssemblyName,
                BuildMvid = EmitPipelineMvid(r.AssemblyPath!),
                Edges = DependencyEdgeExtraction.UniqueTargets(r.AssemblyName, [.. r.UsedReferences
                    .Where(n => inTree.Contains(n) && !string.Equals(n, r.AssemblyName, StringComparison.OrdinalIgnoreCase))
                    .Select(n => new MeshWeaver.Mesh.DependencyEdge { Target = n, Kind = MeshWeaver.Mesh.DependencyEdgeKinds.Module }),
                    // A platform-named assembly this run built from source is in-tree (a Module
                    // edge above), never also a Platform one.
                    .. r.OtherEdges.Where(e => !(e.Kind == MeshWeaver.Mesh.DependencyEdgeKinds.Platform && inTree.Contains(e.Target)))]),
            })
            .OrderBy(e => e.Source, StringComparer.Ordinal)
            .ToImmutableArray();
        var failed = built.Where(r => !r.IsGreen).Select(r => r.AssemblyName)
            .OrderBy(n => n, StringComparer.Ordinal).ToImmutableArray();
        return DependencyEdgesFile.WriteDocument(outputDirectory,
            new DependencyEdgesFile.Document(DependencyEdgesFile.Schema, identity, null, sets, failed)
            {
                // The EVALUATED declarations this build compiled from — imports, conditions and
                // property expansion applied — so the reconciliation never re-reads raw XML.
                Measured = models is null
                    ? [DependencyEdgesFile.Measures.ReferencedAssemblies, DependencyEdgesFile.Measures.DynamicBindings]
                    : DependencyEdgesFile.Measures.ModuleBuild,
                Declarations = models is null
                    ? ImmutableSortedDictionary<string, DependencyEdgesFile.DeclaredDependencies>.Empty
                    : built.Where(r => r.IsGreen && models.ContainsKey(r.ProjectPath))
                        .ToImmutableSortedDictionary(
                            r => r.AssemblyName,
                            r => new DependencyEdgesFile.DeclaredDependencies(
                                [.. models[r.ProjectPath].ProjectReferences
                                    .Select(p => models.TryGetValue(p, out var m) ? m.AssemblyName : Path.GetFileNameWithoutExtension(p))
                                    .Distinct(StringComparer.OrdinalIgnoreCase)
                                    .OrderBy(n => n, StringComparer.Ordinal)],
                                [.. models[r.ProjectPath].PackageReferences.Select(p => p.Id)
                                    .Distinct(StringComparer.OrdinalIgnoreCase)
                                    .OrderBy(n => n, StringComparer.Ordinal)]),
                            StringComparer.Ordinal),
            });
    }

    private static string? EmitPipelineMvid(string assemblyPath)
    {
        using var stream = File.OpenRead(assemblyPath);
        using var pe = new System.Reflection.PortableExecutable.PEReader(stream);
        var reader = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
        return reader.GetGuid(reader.GetModuleDefinition().Mvid).ToString("N");
    }

    private static Report Fatal(Options options, Sink sink, Stopwatch wall, string platformVersion, string message)
    {
        sink.Error(message);
        options.Output.WriteLine($"build-project: FATAL — {message}");
        return new Report(options.AppDirectory, platformVersion, [], wall.Elapsed, sink.Seal(false), message);
    }

    /// <summary>Resolves a directory to the single <c>.csproj</c> it holds, or takes the file given.</summary>
    internal static string ResolveEntryProject(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        if (File.Exists(full))
            return full;
        if (!Directory.Exists(full))
            throw new InvalidOperationException($"'{full}' is neither a project file nor a directory.");
        var projects = Directory.GetFiles(full, "*.csproj").OrderBy(p => p, StringComparer.Ordinal).ToArray();
        return projects.Length switch
        {
            1 => projects[0],
            0 => throw new InvalidOperationException($"'{full}' holds no .csproj."),
            _ => throw new InvalidOperationException(
                $"'{full}' holds {projects.Length} .csproj files ({string.Join(", ", projects.Select(Path.GetFileName))}) "
                + "— name the one to build rather than letting this builder pick."),
        };
    }

    private static ImmutableArray<string> ResolveExtraReferences(Options options, Sink sink)
    {
        var files = ImmutableArray.CreateBuilder<string>();
        foreach (var dir in options.ExtraReferenceDirectories)
        {
            var full = Path.GetFullPath(dir);
            if (!Directory.Exists(full))
                throw new InvalidOperationException(
                    $"--extra-refs '{full}' does not exist. An additional-library directory that is not "
                    + "there would silently supply nothing.");
            foreach (var dll in Directory.GetFiles(full, "*.dll"))
                files.Add(dll);
            sink.Info($"additional libraries: {Directory.GetFiles(full, "*.dll").Length} from {full}");
        }
        return files.ToImmutable();
    }

    /// <summary>
    /// The directory, beside the builder (then under the container's <c>/app</c>), that carries the
    /// SDK's BUILT-IN generators (<c>GeneratedRegex</c>, <c>JsonSerializable</c>,
    /// <c>LibraryImport</c>…). They live in the SDK's targeting pack, not the runtime the image
    /// ships, so the image build stages them here (<c>StageSdkSourceGenerators</c> in this
    /// project's <c>.csproj</c>) and every build picks them up without a flag — the same shipping
    /// pattern as <c>module-libs/</c> (these are plain AnyCPU IL).
    /// </summary>
    public const string SdkGeneratorDirectoryName = "sdk-generators";

    /// <summary>
    /// Expands <c>--generators</c> into assembly paths. A directory contributes its <c>*.dll</c>;
    /// a path that does not exist is a failure, because a generator directory that is not there
    /// would silently run no generator and produce a different assembly.
    ///
    /// <para>The image-shipped <see cref="SdkGeneratorDirectoryName"/> directory is then appended
    /// unconditionally when present — beside the builder first, then under the container's
    /// <c>/app</c>. Absence is NOT an error here: a from-source run on a dev machine has no staged
    /// copy, and a project that uses no SDK generator builds identically either way; a project
    /// that DOES need one still fails by name (the missing-partials diagnostic below names the
    /// generator that never ran), so nothing goes quietly.</para>
    /// </summary>
    private static ImmutableArray<string> ResolveGenerators(Options options, Sink sink)
    {
        var paths = ImmutableArray.CreateBuilder<string>();
        foreach (var entry in options.GeneratorPaths)
        {
            var full = Path.GetFullPath(entry);
            if (Directory.Exists(full))
                paths.AddRange(Directory.GetFiles(full, "*.dll"));
            else if (File.Exists(full))
                paths.Add(full);
            else
                throw new InvalidOperationException(
                    $"--generators '{full}' does not exist. A generator path that is not there runs "
                    + "no generator and silently produces a different assembly.");
        }
        var shipped = new[]
            {
                Path.Combine(AppContext.BaseDirectory, SdkGeneratorDirectoryName),
                Path.Combine(options.AppDirectory, SdkGeneratorDirectoryName),
            }
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.Ordinal)
            .FirstOrDefault(Directory.Exists);
        if (shipped is not null)
        {
            var dlls = Directory.GetFiles(shipped, "*.dll");
            paths.AddRange(dlls);
            sink.Info($"sdk generators: {dlls.Length} from {shipped} (staged by the image build)");
        }
        if (paths.Count > 0)
            sink.Info($"source generators: {paths.Count} candidate assembl(y|ies)");
        return paths.ToImmutable();
    }

    // ── the project graph ──────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The set of projects this run compiles from SOURCE, and the edges between them.
    ///
    /// <para>The rule for a <c>ProjectReference</c> is one decision: <b>a project under the source
    /// root is ours to build; anything else is the container's to supply.</b> The source root is
    /// the directory of the nearest <c>Directory.Build.props</c> above the entry project — the same
    /// boundary MSBuild uses to decide which repository a project belongs to — so a reference into
    /// a sibling module builds, and a reference into the platform's own <c>src/</c> (which exists in
    /// the image as an assembly and not on disk at all) resolves to that assembly.</para>
    /// </summary>
    private sealed record Graph(
        ImmutableArray<string> Order,
        ImmutableDictionary<string, ProjectFile.Model> Models,
        ImmutableDictionary<string, ImmutableArray<string>> Edges,
        ImmutableHashSet<string> ShadowedAssemblyNames)
    {
        /// <summary>
        /// Assembly name → prebuilt DLL for in-root ProjectReferences resolved via
        /// <c>--prebuilt</c> — referenced by every compile in the graph, never rebuilt and never
        /// riding a bundle. (An <c>init</c> property, not a positional parameter — the record
        /// signature rule.)
        /// </summary>
        public ImmutableDictionary<string, string> PrebuiltReferences { get; init; } =
            ImmutableDictionary<string, string>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The ONE source root of the workspace — a <c>ProjectReference</c> inside it is built,
        /// outside it comes from the container. Carried on the graph because it is also the tree the
        /// superseded-entry staleness check reads: the answer to "is this entry still needed" is a
        /// property of the REPOSITORY, never of a narrowed selection. (An <c>init</c> property, not
        /// a positional parameter — the record signature rule.)
        /// </summary>
        public string SourceRoot { get; init; } = string.Empty;

        /// <summary>
        /// One Roslyn reference universe for the whole run — "one workspace": every project in the
        /// graph shares the SAME <see cref="PortableExecutableReference"/> instance per path, so a
        /// reference assembly is opened and its metadata decoded from the filesystem ONCE, and
        /// Roslyn's metadata-keyed symbol caches carry across the graph instead of every project
        /// re-materializing 200+ assemblies (maintainer, 2026-09-01: "create *one* roslyn
        /// workspace with all projects at beginning … and you read from file system directly").
        /// Run-scoped instance state, deliberately not static.
        /// </summary>
        public ConcurrentDictionary<string, PortableExecutableReference> SharedReferences { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        internal PortableExecutableReference Reference(string path) =>
            SharedReferences.GetOrAdd(path, static p => MetadataReference.CreateFromFile(p));

        internal IReadOnlyList<string> DependenciesOf(string id) =>
            Edges.TryGetValue(id, out var deps) ? deps : [];

        internal static Graph Discover(
            ImmutableArray<string> entries, ContainerReferenceSet container, Options options, Sink sink)
        {
            var prebuilt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var directory in options.PrebuiltDirectories)
            {
                var full = Path.GetFullPath(directory);
                if (!Directory.Exists(full))
                    throw new InvalidOperationException(
                        $"--prebuilt '{full}' does not exist. A prebuilt directory that is not there "
                        + "silently rebuilds every module it was supposed to supply — the exact "
                        + "wasted work the flag exists to remove, wearing a green log.");
                foreach (var dll in Directory.GetFiles(full, "*.dll"))
                    prebuilt[Path.GetFileNameWithoutExtension(dll)] = dll;
            }
            if (prebuilt.Count > 0)
                sink.Info($"prebuilt siblings: {prebuilt.Count} assembl(y|ies) — an in-root "
                    + "ProjectReference matching one resolves to it instead of rebuilding");
            // ONE source root for the whole workspace — derived from the first entry, asserted for
            // the rest: a ProjectReference inside it builds, outside it comes from the container,
            // and two entries with different roots would silently give the second one the wrong
            // boundary.
            var sourceRoot = ProjectFile.FindNearest(Path.GetDirectoryName(entries[0])!, "Directory.Build.props") is { } props
                ? Path.GetDirectoryName(props)!
                : Path.GetDirectoryName(entries[0])!;
            foreach (var other in entries.Skip(1))
                if (!other.StartsWith(sourceRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        $"entry '{other}' lies outside the source root '{sourceRoot}' derived from "
                        + $"'{entries[0]}' — one workspace has one root; build separate trees separately");
            sink.Info($"source root: {sourceRoot} (a ProjectReference inside it is built; outside it comes from the container)");

            var models = ImmutableDictionary.CreateBuilder<string, ProjectFile.Model>(StringComparer.OrdinalIgnoreCase);
            var edges = ImmutableDictionary.CreateBuilder<string, ImmutableArray<string>>(StringComparer.OrdinalIgnoreCase);
            var prebuiltReferences = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var pending = new Stack<string>();
            foreach (var entry in entries)
                pending.Push(entry);

            while (pending.Count > 0)
            {
                var current = pending.Pop();
                if (models.ContainsKey(current)) continue;
                var model = ProjectFile.Load(
                    current, options.Accept, options.Properties, [.. options.LoadedExtensions.Select(e => e.Extension)]);
                models[current] = model;
                foreach (var target in model.UnexecutedTargets)
                    sink.Warn($"{Path.GetFileName(current)}: target not executed — {target}");

                var dependencies = ImmutableArray.CreateBuilder<string>();
                foreach (var reference in model.ProjectReferences)
                {
                    var referenceAssembly = Path.GetFileNameWithoutExtension(reference);
                    if (prebuilt.TryGetValue(referenceAssembly, out var prebuiltDll))
                    {
                        prebuiltReferences[referenceAssembly] = prebuiltDll;
                        sink.Info(
                            $"{Path.GetFileNameWithoutExtension(current)}: ProjectReference {referenceAssembly} "
                            + "→ PREBUILT (this run already built it; not rebuilding the mesh)");
                        continue;
                    }
                    var inSourceTree = File.Exists(reference)
                        && reference.StartsWith(sourceRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                    if (inSourceTree)
                    {
                        dependencies.Add(reference);
                        pending.Push(reference);
                        continue;
                    }
                    var assemblyName = Path.GetFileNameWithoutExtension(reference);
                    if (container.FindAssembly(assemblyName) is not null)
                    {
                        sink.Info(
                            $"{Path.GetFileNameWithoutExtension(current)}: ProjectReference {assemblyName} "
                            + "→ the container's assembly");
                        continue;
                    }
                    throw new InvalidOperationException(
                        $"{current}: ProjectReference '{reference}' is outside the source root and the "
                        + $"container carries no '{assemblyName}.dll'. This builder resolves a reference "
                        + "from the source tree or from the image, and there is no third place — supply it "
                        + "with --extra-refs, or build against an image that has it.");
                }
                edges[current] = dependencies.ToImmutable();
            }

            var shadowed = models.Values.Select(m => m.AssemblyName)
                .Concat(prebuiltReferences.Keys)
                .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
            return new Graph(
                [.. models.Keys.OrderBy(k => k, StringComparer.Ordinal)],
                models.ToImmutable(), edges.ToImmutable(), shadowed)
            {
                PrebuiltReferences = prebuiltReferences.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase),
                SourceRoot = sourceRoot,
            };
        }
    }

    /// <summary>
    /// Adds <see cref="Options.SupersededImageAssemblies"/> to the graph's shadow set, so the
    /// container's copy of each is left OUT of every compile's reference set in this run.
    /// Fails closed — an input that silently does nothing is the trapdoor a gate must never have.
    ///
    /// <para><b>Four refusals, three about the input's shape and one about its LIFETIME.</b> An
    /// empty name, a name the image does not carry, and a name the run already builds from source
    /// are answered from the option and the graph alone. The fourth —
    /// <see cref="SupersededEntryStaleness"/>, #3223 — answers the question the other three
    /// structurally cannot: the entry was correct when it was written and has since outlived the
    /// image rebuild that retired it. It is checked HERE, before a single project compiles, so the
    /// run that first has a stale entry names the entry instead of dying <c>CS0246</c> somewhere in
    /// the consuming code with the declaration that caused it nowhere in the message.</para>
    /// </summary>
    private static Graph DropSupersededImageAssemblies(
        Graph graph, ContainerReferenceSet container, Options options, Sink sink)
    {
        if (options.SupersededImageAssemblies.Count == 0)
            return graph;

        var dropped = ImmutableHashSet.CreateBuilder<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in options.SupersededImageAssemblies)
        {
            var name = raw?.Trim() ?? string.Empty;
            if (name.Length == 0)
                throw new InvalidOperationException(
                    "--superseded-image-assembly was given an empty name. Name the assembly whose "
                    + "image copy this run supersedes, or omit the option.");

            if (!container.AssembliesByName.ContainsKey(name))
                throw new InvalidOperationException(
                    $"--superseded-image-assembly '{name}': the container at {container.AppDirectory} "
                    + "carries no such assembly. Either the name is wrong, or the image already stopped "
                    + "shipping it and this input is STALE — remove it. (Refusing rather than ignoring: "
                    + "an input that does nothing reads exactly like an input that worked.)");

            if (graph.ShadowedAssemblyNames.Contains(name))
                throw new InvalidOperationException(
                    $"--superseded-image-assembly '{name}': this run already builds it from source, so "
                    + "its image copy is shadowed anyway and the option is redundant. Remove it — the "
                    + "option exists for the assembly a move made UNREACHABLE, not for one in the graph.");

            dropped.Add(name);
        }

        var names = dropped.ToImmutable();

        // ── the fourth refusal: IS THE ENTRY STILL NEEDED? (#3223) ─────────────────────────────
        // The three checks above all fire on the input's shape; none of them can see an entry that
        // was right when it was written and has since been retired by an image rebuild. That entry
        // is not inert — it keeps a real image assembly out of the reference set, and the day
        // something needs a different type from it the build dies CS0246 in the consuming code.
        //
        // 🚨 The source side is the REPOSITORY, never this run's selection. The pack lane narrows
        // what it compiles (a PR-scoped diff; a ledger that hands back reused bundles), so on most
        // runs the module that owns the moved type is not in the graph — reading the run's
        // compilations as the source side would red ordinary narrowed PRs during exactly the wave
        // the entry exists to serve.
        var indexClock = Stopwatch.StartNew();
        var source = SupersededEntryStaleness.ForSourceRoot(
            graph.SourceRoot, [.. options.LoadedExtensions.Select(e => e.Extension)]);
        sink.Info(
            $"superseded: indexed {source.FilesScanned} source file(s) under {source.SourceRoot} — "
            + $"{source.DeclaredTypeCount} top-level C# type name(s) in {indexClock.ElapsedMilliseconds} ms "
            + "(the staleness check's source side is the repository, not this run's selection)");

        foreach (var name in names.OrderBy(n => n, StringComparer.Ordinal))
        {
            var path = container.AssembliesByName[name];
            var overlap = source.Measure(name, path);
            if (overlap.IsStale)
                throw new InvalidOperationException(
                    $"--superseded-image-assembly '{name}': STALE — the image's copy at {path} carries "
                    + $"{overlap.ImageTypeCount} top-level type(s) and this repository's source under "
                    + $"{source.SourceRoot} declares NONE of them, so there is nothing left for the "
                    + "entry to supersede. The pinned image was rebuilt after the move that made the "
                    + $"entry necessary. DELETE '{name}' from the caller's superseded-image-assemblies "
                    + "input (and from any --superseded-image-assembly argument). Left in place it "
                    + "keeps a real image assembly out of the reference set, and the first compile "
                    + "that needs a different type from it fails CS0246 naming the consuming code "
                    + "rather than this declaration.");
            sink.Info(
                $"superseded: '{name}' is still needed — the image's copy carries {overlap.ImageTypeCount} "
                + $"top-level type(s), {overlap.StillDefinedInSource.Length} of which this repository also "
                + "declares (e.g. "
                + string.Join(", ", overlap.StillDefinedInSource.Take(3))
                + (overlap.StillDefinedInSource.Length > 3 ? ", …" : "") + ")");
        }

        sink.Info(
            $"superseded: {names.Count} image assembl(y|ies) dropped from the reference set — "
            + string.Join(", ", names.OrderBy(n => n, StringComparer.Ordinal))
            + " (this repository's source now defines types they still contain)");
        return graph with { ShadowedAssemblyNames = graph.ShadowedAssemblyNames.Union(names) };
    }

    // ── the compile ────────────────────────────────────────────────────────────────────────────

    private static ProjectResult Compile(
        ProjectFile.Model model,
        Graph graph,
        ContainerReferenceSet container,
        ImmutableArray<string> extraReferences,
        ImmutableArray<string> generators,
        SourceGeneratorLedger generatorLedger,
        ModuleLibrariesShelf? shelf,
        Options options,
        Sink sink,
        string workRoot,
        IReadOnlyList<ProjectResult> dependencies)
    {
        var clock = Stopwatch.StartNew();
        var name0 = model.AssemblyName;
        // LIVENESS, not narration: after the quieting, a nullable-heavy project (MeshWeaver.AI:
        // minutes of flow analysis) printed its start line and then NOTHING until the verdict —
        // "it is completely blank" (maintainer, 2026-09-01), indistinguishable from a hang. One
        // bounded heartbeat per half-minute of actual compiling; `using` disposes it on every
        // return path, so a finished project can never keep ticking.
        using var liveness = Observable
            .Interval(TimeSpan.FromSeconds(30))
            .Subscribe(_ => sink.Info(
                $"[{name0}] still compiling — {clock.Elapsed.TotalSeconds:F0}s elapsed"
                + (model.CompileItems.Length > 100
                    ? " (nullable flow analysis dominates large projects)" : "")));
        var name = Path.GetFileNameWithoutExtension(model.ProjectPath);
        var extensionGenerated = 0;
        var extensionInputs = string.Concat(model.Extensions.Values
            .Where(c => c.Summary.Length > 0)
            .Select(c => $" + {c.Summary}"));
        sink.Info($"[{name}] start — {model.CompileItems.Length} source file(s)"
                  + extensionInputs + ", "
                  + $"target {(model.TargetFramework.Length > 0 ? model.TargetFramework : "(unset)")}, "
                  + $"nullable {model.NullableOptions}, "
                  + $"warnings-as-errors {(model.TreatWarningsAsErrors ? "on" : "off")}");

        // The NAMES matter (a manifest resource is asked for BY NAME months later, and a wrong
        // name is a null stream, not an error) — but 37 lines per project is CI spam, so the
        // count is the default and the names come back with --verbose when a mismatch needs
        // comparing. Capped even then: MeshWeaver.Documentation embeds hundreds.
        if (!model.EmbeddedResources.IsEmpty)
        {
            sink.Info($"[{name}] embedded resources: {model.EmbeddedResources.Length}"
                + (options.Verbose ? "" : " (names with --verbose)"));
            foreach (var resource in (options.Verbose ? model.EmbeddedResources.Take(MaxListedResources) : []))
                sink.Info($"[{name}]   {resource.ManifestName}  ({resource.Origin})");
            if (options.Verbose && model.EmbeddedResources.Length > MaxListedResources)
                sink.Info($"[{name}]   … and {model.EmbeddedResources.Length - MaxListedResources} more");
        }
        // A resource the operator ACCEPTED away is still missing from the assembly, so it is a
        // WARNING every time — never a footnote on the accept token.
        foreach (var skipped in model.SkippedResources)
            sink.Warn($"[{name}] resource NOT embedded — {skipped}");

        // Packages: the container is authoritative for what the container HAS. Anything it does not
        // have is an ADDITIONAL library, and this mode cannot invent one.
        var unresolved = ImmutableArray.CreateBuilder<string>();
        var shelfResolutions = new List<ModuleLibrariesShelf.Resolution>();
        var containerResolved = 0;
        var extraByName = extraReferences.ToDictionary(
            p => Path.GetFileNameWithoutExtension(p)!, p => p, StringComparer.OrdinalIgnoreCase);
        foreach (var package in model.PackageReferences)
        {
            var resolution = container.Resolve(package.Id);
            if (resolution.Supplied)
            {
                if (options.Verbose)
                    sink.Info($"[{name}] package {package.Id} → the container "
                              + $"({resolution.Version ?? package.Version ?? "version unknown"})");
                containerResolved++;
                continue;
            }
            if (extraByName.ContainsKey(package.Id))
            {
                sink.Info($"[{name}] package {package.Id} → --extra-refs");
                continue;
            }
            if (shelf?.Resolve(package.Id, n => container.FindAssembly(n) is not null)
                is { } fromShelf)
            {
                shelfResolutions.Add(fromShelf);
                sink.Info($"[{name}] package {package.Id} → the module-libraries shelf "
                    + $"({fromShelf.Version}); {fromShelf.RideFiles.Length} file(s) ride the bundle");
                continue;
            }
            unresolved.Add(package.Id);
        }
        if (containerResolved > 0 && !options.Verbose)
            sink.Info($"[{name}] {containerResolved} package(s) resolved from the container (per-package detail with --verbose)");
        if (unresolved.Count > 0)
        {
            var message =
                $"{unresolved.Count} PackageReference(s) the container does not supply: "
                + string.Join(", ", unresolved)
                + ". This mode resolves references from the image, the module-libraries shelf and "
                + "--extra-refs only — there is no NuGet here. Only libraries ADDITIONAL to the platform "
                + "have to be specified, and these are they: add the package to the module repository's "
                + "shelf (the project its lane publishes as --module-libs; its deps.json is the ride "
                + "closure), pass --extra-refs <dir>, or build against an image that carries them.";
            sink.Error($"[{name}] {message}");
            return new ProjectResult(model.ProjectPath, model.AssemblyName, clock.Elapsed,
                model.CompileItems.Length, 0, 0, null, unresolved.ToImmutable(), message);
        }

        // 🚨 WHAT RIDES IS NOT WHAT RESOLVED. The loop above answered "can this compile", and for
        // that the container is authoritative. The bundle's closure is a different question with a
        // different answer: /app is ONE PORTAL's composition, and a portal with a module compiled
        // into it carries that module's private dependencies — so reading "/app has it" as "the
        // platform supplies it" drops them from the bundle and the module faults everywhere else
        // (MeshWeaver.Plugins#1043). The shared framework is the only sound omission.
        var privateClosure = PrivateClosure.Derive(
            model.PackageReferences.Select(p => p.Id), container, shelf);
        foreach (var absent in privateClosure.Missing)
            sink.Warn($"[{name}] private closure: no file for '{absent}' in the image or on the "
                + "shelf — it cannot ride, and a bundle missing part of its closure faults at first use");
        // 🚨 A DECLARED native with no bytes anywhere is named per file (#4126). It is the one
        // drop that produces no compile error, no load error and no rendering defect — only a
        // DllNotFoundException at the first P/Invoke, arbitrarily far from the build that caused it.
        foreach (var absent in privateClosure.NativesMissing)
            sink.Warn($"[{name}] private closure: a package declares the native payload '{absent}' "
                + "and neither the image nor the shelf carries the file — it cannot ride, and the "
                + "module will throw DllNotFoundException at its first P/Invoke");
        // 🚨 ARMED (#4445): an asset the private closure declares for the bundle's TARGET RID that
        // this lane does not carry refuses the module — the same findings the SDK lane's
        // module-pack refuses on. An asset for a RID no bundle targets is information only.
        foreach (var foreign in privateClosure.NotTargeted)
            sink.Info($"[{name}] private closure: {foreign}");
        if (RefuseUncarried(name, privateClosure, sink.Error) is { } refusal)
            return new ProjectResult(model.ProjectPath, model.AssemblyName, clock.Elapsed,
                model.CompileItems.Length, privateClosure.Uncarried.Length, 0, null, [], refusal);
        if (!privateClosure.Rides.IsEmpty)
            sink.Info($"[{name}] private closure: {privateClosure.Rides.Length} assembl(y|ies) ride "
                + $"the bundle, {privateClosure.FrameworkResolved.Length} left to the shared framework"
                + (options.Verbose
                    ? " — " + string.Join(", ", privateClosure.Rides.Select(r => $"{r.AssemblyName} ({r.Source})"))
                    : " (names with --verbose)"));
        // 🚨 Stated whenever there are any, and it names the RIDS — because the container lane
        // resolves against ONE image, which is ONE rid. A bundle built here therefore carries that
        // rid's engine and no other, and a host on a different rid falls back to the runtime's own
        // probing. That is strictly better than the nothing it carried before #4126, and it is a
        // limit a reader has to be able to see rather than deduce.
        if (!privateClosure.Natives.IsEmpty)
            sink.Info($"[{name}] private closure: {privateClosure.Natives.Length} native payload(s) "
                + "ride the bundle — "
                + string.Join(", ", privateClosure.Natives.Select(n => $"{n.RelativePath} ({n.Source})")));

        // The reference set: the whole container, MINUS every assembly this run builds from source
        // (its own included) — two definitions of one type is the CS0433 family, and the local build
        // is the one under test. Plus the dependency projects' fresh outputs and any additional
        // libraries.
        var references = ImmutableArray.CreateBuilder<MetadataReference>();
        foreach (var (assemblyName, path) in container.AssembliesByName)
        {
            if (graph.ShadowedAssemblyNames.Contains(assemblyName)) continue;
            if (extraByName.ContainsKey(assemblyName)) continue;
            references.Add(graph.Reference(path));
        }
        foreach (var extra in extraReferences)
            references.Add(graph.Reference(extra));
        foreach (var prebuiltDll in graph.PrebuiltReferences.Values)
            references.Add(graph.Reference(prebuiltDll));
        // Two shelf packages can share a transitive; each names the full closure, so dedupe by path.
        var shelfReferencePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fromShelf in shelfResolutions)
            foreach (var file in fromShelf.ReferenceFiles)
                if (shelfReferencePaths.Add(file))
                    references.Add(graph.Reference(file));
        foreach (var dependency in dependencies)
            if (dependency.AssemblyPath is { Length: > 0 } dll)
                references.Add(graph.Reference(dll));

        var parseOptions = new CSharpParseOptions(
                model.LanguageVersion,
                // 🚨 ALWAYS Diagnose, whatever GenerateDocumentationFile says. CS1574 (unresolvable
                // cref), CS0419 (ambiguous cref) and CS1570 (malformed doc XML) are real defects,
                // and a builder that cannot see them is not reproducing the SDK's build.
                DocumentationMode.Diagnose)
            .WithPreprocessorSymbols(model.DefineConstants
                .Concat(ProjectFile.FrameworkSymbols(model.TargetFramework))
                .Distinct(StringComparer.Ordinal));

        var trees = ImmutableArray.CreateBuilder<SyntaxTree>(model.CompileItems.Length + 2);
        if (!model.GlobalUsings.IsEmpty)
            trees.Add(CSharpSyntaxTree.ParseText(
                SourceText.From(
                    string.Join('\n', model.GlobalUsings.Select(u => $"global using global::{u};")) + "\n",
                    Encoding.UTF8),
                parseOptions, path: GlobalUsingsPath));

        // 🔴 THE ASSEMBLY'S IDENTITY. Without this tree Roslyn emits its own default — 0.0.0.0 —
        // and NOTHING goes red: the compile is green, the DLL loads, and the failure arrives later
        // in a different process as `FileNotFoundException: … Version=3.0.0.0`. Synthesized here
        // rather than in ProjectFile because it is a compile INPUT, exactly as the SDK's generated
        // <Project>.AssemblyInfo.cs is a Compile item.
        var assemblyInfo = model.AssemblyInfo;
        if (assemblyInfo.Generate && !assemblyInfo.Attributes.IsEmpty)
        {
            trees.Add(CSharpSyntaxTree.ParseText(
                SourceText.From(RenderAssemblyInfo(assemblyInfo.Attributes), Encoding.UTF8),
                parseOptions, path: AssemblyInfoPath));
            sink.Info(
                $"[{name}] assembly identity — AssemblyVersion {assemblyInfo.AssemblyVersion}, "
                + $"FileVersion {assemblyInfo.FileVersion}, "
                + $"InformationalVersion {assemblyInfo.InformationalVersion}"
                + (assemblyInfo.SourceRevisionApplied
                    ? string.Empty
                    : " (no SourceRevisionId: this builder runs no git, so the SDK's +<sha> suffix on "
                      + "InformationalVersion is absent — pass --property SourceRevisionId=<sha> to "
                      + "reproduce it)"));
        }
        else if (!assemblyInfo.Generate)
        {
            // GenerateAssemblyInfo=false means the project supplies its own attributes; synthesizing
            // a second set is CS0579, so this is a deliberate no-op — said out loud, because an
            // assembly with no identity attributes at all is otherwise indistinguishable from this
            // builder having forgotten them.
            sink.Info(
                $"[{name}] GenerateAssemblyInfo=false — no identity attributes synthesized; the "
                + "project's own sources supply them.");
        }
        foreach (var file in model.CompileItems)
        {
            try
            {
                using var stream = File.OpenRead(file);
                trees.Add(CSharpSyntaxTree.ParseText(SourceText.From(stream, Encoding.UTF8), parseOptions, path: file));
            }
            catch (IOException ex)
            {
                var message = $"could not read source file '{file}' — {ex.Message}";
                sink.Error($"[{name}] {message}");
                return new ProjectResult(model.ProjectPath, model.AssemblyName, clock.Elapsed,
                    model.CompileItems.Length, 1, 0, null, [], message);
            }
        }

        var specific = ImmutableDictionary.CreateBuilder<string, ReportDiagnostic>(StringComparer.OrdinalIgnoreCase);
        // 🚨 DOC-QUALITY vs DOC-COMPLETENESS, and the split is the whole reason DocumentationMode is
        // pinned to Diagnose above. CS1574 (unresolved cref), CS0419 (ambiguous cref) and CS1570
        // (malformed XML) are real defects and must surface whatever the project asked for. The
        // COMPLETENESS family — CS1591 missing member doc, CS1573 missing param, CS1712 missing
        // typeparam — is emitted by csc only when /doc is requested, so a project with
        // GenerateDocumentationFile=false would see warnings the SDK never produces. Suppressed
        // FIRST, so a project that names one of them itself still wins.
        if (!model.GenerateDocumentationFile)
            foreach (var id in DocCompletenessDiagnostics)
                specific[id] = ReportDiagnostic.Suppress;
        foreach (var id in model.NoWarn)
            specific[id] = ReportDiagnostic.Suppress;
        foreach (var id in model.WarningsNotAsErrors)
            specific[id] = ReportDiagnostic.Warn;
        foreach (var id in model.WarningsAsErrors)
            specific[id] = ReportDiagnostic.Error;

        // 🚨 OUR OWN options object. EmitPipeline.CreateCompilationOptions feeds
        // GeneratedInputIdentity.OptionsFingerprint — the key every cached NodeType assembly is
        // filed under — so it must not acquire a project's settings.
        var compilationOptions = new CSharpCompilationOptions(model.OutputKind)
            .WithNullableContextOptions(model.NullableOptions)
            .WithOptimizationLevel(OptimizationLevel.Release)
            .WithPlatform(Platform.AnyCpu)
            .WithAllowUnsafe(model.AllowUnsafe)
            .WithDeterministic(true)
            // #9292: the workspace's ABSOLUTE paths must not reach the bytes. Without a path map the
            // PDB's document names, every [CallerFilePath] constant and the DLL's CodeView pdb path
            // carried the checkout and output directories, so one source built in two workspaces gave
            // two content hashes and two MVIDs: per-module reuse and the clean-build comparison
            // (BuildQueue 7.2/7.4) read the same build as two. The same map an SDK build applies under
            // ContinuousIntegrationBuild=true: the source root becomes `/_/`.
            .WithSourceReferenceResolver(new SourceFileResolver(
                ImmutableArray<string>.Empty, Path.GetDirectoryName(model.ProjectPath), WorkspacePathMap(graph.SourceRoot, workRoot)))
            .WithConcurrentBuild(true)
            .WithGeneralDiagnosticOption(model.TreatWarningsAsErrors ? ReportDiagnostic.Error : ReportDiagnostic.Default)
            .WithSpecificDiagnosticOptions(specific.ToImmutable());

        var compilation = CSharpCompilation.Create(
            model.AssemblyName, trees, references, compilationOptions);

        // 🚨 EXTENSIONS FIRST. A build extension's source kind becomes C# through a Roslyn source
        // generator (Razor: `.razor` → component partials), so a project whose extension inputs have
        // not been generated is not "a project with errors" — it is a project that was never fully
        // read. Running them before any other generator also means an ordinary `--generators`
        // generator sees their output, exactly as csc does.
        foreach (var loaded in options.LoadedExtensions)
        {
            if (!model.Extensions.TryGetValue(loaded.Extension.Name, out var contribution))
                continue;
            try
            {
                var run = contribution.Generators(new GeneratorContext(
                    name,
                    loaded.Directory,
                    options.AppDirectory,
                    options.ExtensionOptions
                        .Where(o => loaded.Extension.OptionNames.Contains(o.Key, StringComparer.OrdinalIgnoreCase))
                        .ToImmutableDictionary(o => o.Key, o => o.Value, StringComparer.OrdinalIgnoreCase),
                    sink.Logger));
                if (run is null)
                    continue;
                sink.Info(
                    $"[{name}] {run.Label}: {run.AdditionalTexts.Length} file(s) through "
                    + $"{run.Generators.Length} generator(s) from {run.Description}");
                var driver = CSharpGeneratorDriver.Create(run.Generators, run.AdditionalTexts, parseOptions, run.Options);
                driver.RunGeneratorsAndUpdateCompilation(compilation, out var updated, out var generatorDiagnostics);
                var generated = updated.SyntaxTrees.Count() - compilation.SyntaxTrees.Count();
                if (generated <= 0 && run.MustProduceOutput)
                    // 🚨 A generator that ran and produced nothing is the WORST outcome available: the
                    // build goes on to fail as if the inputs were broken, and the real answer — "the
                    // generator saw no input it recognised" — is nowhere. So it is a failure here.
                    throw new BuildExtensionException(
                        $"{Path.GetFileNameWithoutExtension(model.ProjectPath)}: the {run.Label} generator ran over "
                        + $"{run.AdditionalTexts.Length} file(s) and emitted NOTHING. That is not a compile error, "
                        + $"it is a generator that did not recognise its input — {run.NothingProducedHint}"
                        + (generatorDiagnostics.IsDefaultOrEmpty
                            ? "; the generator reported no diagnostic of its own."
                            : ": " + string.Join("; ", generatorDiagnostics.Select(d => d.ToString()))));
                // 🚨 An ERROR the generator reports is a failed build, exactly as csc treats it — and
                // it is invisible anywhere else: generator-driver diagnostics are not part of the
                // updated compilation's diagnostics, and a generator can report one (Razor's RZ
                // errors) while still emitting C# that compiles. Logged as a warning, the project
                // came out green with the input silently mis-generated.
                var generatorErrors = generatorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToImmutableArray();
                if (!generatorErrors.IsEmpty)
                {
                    foreach (var diagnostic in generatorErrors)
                        sink.Error($"[{name}] {run.Label.ToLowerInvariant()}: {Render(diagnostic)}");
                    var failure = $"{Path.GetFileNameWithoutExtension(model.ProjectPath)}: the {run.Label} generator "
                        + $"reported {generatorErrors.Length} error(s): "
                        + string.Join("; ", generatorErrors.Take(5).Select(d => d.ToString()))
                        + (generatorErrors.Length > 5 ? "; …" : "");
                    return new ProjectResult(model.ProjectPath, model.AssemblyName, clock.Elapsed,
                        model.CompileItems.Length, generatorErrors.Length, 0, null, [], failure);
                }
                compilation = (CSharpCompilation)updated;
                extensionGenerated += Math.Max(generated, 0);
                foreach (var diagnostic in generatorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Warning))
                    sink.Warn($"[{name}] {run.Label.ToLowerInvariant()}: {Render(diagnostic)}");
                sink.Info($"[{name}] {run.Label}: {generated} generated document(s)");
            }
            catch (BuildExtensionException ex)
            {
                sink.Error($"[{name}] {ex.Message}");
                return new ProjectResult(model.ProjectPath, model.AssemblyName, clock.Elapsed,
                    model.CompileItems.Length, 1, 0, null, [], ex.Message);
            }
        }

        // Phase timing: the CI receipt for MeshWeaver.AI read "OK … in 558956 ms" with nine silent
        // minutes between the identity line and the verdict — a duration with no phases is a
        // number nobody can act on. Each phase now reports itself.
        var phase = System.Diagnostics.Stopwatch.StartNew();
        if (!generators.IsEmpty)
        {
            compilation = GeneratorPipeline.RunSourceGenerators(
                compilation, generators, generatorLedger, model.ProjectPath, sink.Logger, CancellationToken.None);
            sink.Info($"[{name}] phase: source generators {phase.ElapsedMilliseconds} ms");
        }

        phase.Restart();
        var errors = 0;
        var warnings = 0;
        var missingGeneratorPartials = 0;
        var errorDiagnostics = new List<Diagnostic>();
        // 🚨 ONE body pass, like csc. GetDiagnostics() binds and flow-analyzes every method body,
        // and the Emit below then lowers them ALL AGAIN — measured on MeshWeaver.AI (168
        // nullable-heavy files): 82s analysis + 79s emit locally, 559s inside the CI container,
        // for work csc does once. So the upfront pass reads only parse + declaration diagnostics
        // (imports, signatures, partials — including the CS8795/CS0115 generator signatures
        // classified below); body diagnostics surface from the emit itself, whose EmitResult
        // carries every one.
        foreach (var diagnostic in compilation.GetParseDiagnostics()
                     .Concat(compilation.GetDeclarationDiagnostics()))
        {
            switch (diagnostic.Severity)
            {
                case DiagnosticSeverity.Error:
                    errors++;
                    if (diagnostic.Id is "CS8795" or "CS8785" or "CS9248")
                        missingGeneratorPartials++;
                    errorDiagnostics.Add(diagnostic);
                    sink.Error($"[{name}] {Render(diagnostic)}");
                    break;
                case DiagnosticSeverity.Warning:
                    warnings++;
                    sink.Warn($"[{name}] {Render(diagnostic)}");
                    break;
                default:
                    break;
            }
        }

        sink.Info($"[{name}] phase: declaration analysis {phase.ElapsedMilliseconds} ms");
        phase.Restart();

        if (errors > 0)
        {
            if (generators.IsEmpty && missingGeneratorPartials > 0)
                // 🚨 Name the CAUSE, not the symptom. A project using [GeneratedRegex],
                // [LoggerMessage] or [JsonSerializable] produces a WALL of CS8795 "partial method
                // must have an implementation part" when its generator did not run — which reads
                // like broken source and is not. The generator lives in the .NET SDK; a MeshWeaver
                // image ships the RUNTIME, so it is genuinely absent here.
                sink.Error(
                    $"[{name}] {missingGeneratorPartials} of those errors are unimplemented partial "
                    + "members — the signature of a SOURCE GENERATOR that did not run. The SDK's "
                    + "built-in generators (GeneratedRegex, LoggerMessage, JsonSerializable) ship in "
                    + "the .NET SDK, not in a runtime image, so this container has none. Supply them "
                    + "with --generators <dir>, or the project cannot be built in this mode.");
            // A build extension names its own cause (the Razor extension reads CS0115 in a project it
            // found no components in as "the components were never offered to the generator").
            foreach (var loaded in options.LoadedExtensions)
                if (loaded.Extension.DiagnoseErrors(
                        name, model.Extensions.GetValueOrDefault(loaded.Extension.Name), errorDiagnostics) is { } hint)
                    sink.Error(hint);
            sink.Error($"[{name}] RED — {errors} error(s), {warnings} warning(s) in {clock.Elapsed.TotalMilliseconds:F0} ms");
            return new ProjectResult(model.ProjectPath, model.AssemblyName, clock.Elapsed,
                model.CompileItems.Length, errors, warnings, null, [],
                $"{errors} compile error(s)") { ExtensionGeneratedSources = extensionGenerated };
        }
        if (warnings > 0 && !options.AllowWarnings)
        {
            sink.Error(
                $"[{name}] RED — {warnings} warning(s), and the no-warn policy is on. Fix them, add them "
                + "to the project's NoWarn, or pass --allow-warnings to build anyway.");
            return new ProjectResult(model.ProjectPath, model.AssemblyName, clock.Elapsed,
                model.CompileItems.Length, 0, warnings, null, [],
                $"{warnings} warning(s) under the no-warn policy");
        }

        var outputDirectory = Path.Combine(workRoot, model.AssemblyName);
        Directory.CreateDirectory(outputDirectory);
        try
        {
            // The platform's own verified emit: emit to memory, write, and prove the file on disk IS
            // the image that was emitted (EmittedArtifact). Nothing here re-implements it.
            var artifact = EmitPipeline.EmitCompilationToDirectory(
                compilation, model.AssemblyName, model.ProjectPath, outputDirectory,
                ManifestResources(model), CancellationToken.None);
            sink.Info($"[{name}] phase: emit {phase.ElapsedMilliseconds} ms");
            if (!artifact.MatchesFileOnDisk(out var reason))
            {
                sink.Error($"[{name}] RED — the emitted assembly did not survive the write: {reason}");
                return new ProjectResult(model.ProjectPath, model.AssemblyName, clock.Elapsed,
                    model.CompileItems.Length, 0, warnings, null, [], reason);
            }
            // Body-level warnings arrive from the emit (the single body pass); under
            // warnings-as-errors they were already escalated inside the Emit and threw. This is
            // the same no-warn policy gate as the declaration pass above, applied to the rest.
            //
            // 🚨 The emit's list is now UNCAPPED (it used to stop at 50 and append a
            // "… and N more" pseudo-entry, which this loop printed and the count below counted as
            // one warning). A project build's warning count is a verdict number — "RED, N
            // warning(s)" — so an honest N matters more here than a short log, and the honest N is
            // what the policy line now reports.
            foreach (var bodyWarning in artifact.Warnings)
                sink.Warn($"[{name}] {bodyWarning.Describe()}");
            warnings += artifact.Warnings.Count;
            if (artifact.Warnings.Count > 0 && !options.AllowWarnings)
            {
                sink.Error(
                    $"[{name}] RED — {warnings} warning(s), and the no-warn policy is on. Fix them, add them "
                    + "to the project's NoWarn, or pass --allow-warnings to build anyway.");
                return new ProjectResult(model.ProjectPath, model.AssemblyName, clock.Elapsed,
                    model.CompileItems.Length, 0, warnings, null, [],
                    $"{warnings} warning(s) under the no-warn policy");
            }
            NameTheDocumentationFile(outputDirectory, model);
            var staticAssets = EmitStaticAssets(
                outputDirectory, model, options.LoadedExtensions, shelf, shelfResolutions, sink, name);
            if (staticAssets.Refusal is { } assetRefusal)
            {
                // 🚨 RED, not a warning. The SDK makes this an ERROR (BLAZOR106) and the reason is
                // this issue: a JS module that does not ship is invisible until a browser asks for
                // it, and by then it is a 404 in a view pack nobody can fix from the portal.
                sink.Error($"[{name}] RED — {assetRefusal}");
                return new ProjectResult(model.ProjectPath, model.AssemblyName, clock.Elapsed,
                    model.CompileItems.Length, 1, warnings, null, [], assetRefusal);
            }
            sink.Info(
                $"[{name}] OK — {model.CompileItems.Length} source file(s)"
                + (extensionGenerated == 0 ? "" : extensionInputs)
                + (model.EmbeddedResources.IsEmpty ? "" : $" + {model.EmbeddedResources.Length} resource(s)")
                + string.Concat(staticAssets.Summaries.Select(s => $" + {s}"))
                + $", {warnings} warning(s), "
                + $"{artifact.Length} bytes in {clock.Elapsed.TotalMilliseconds:F0} ms → {artifact.DllPath}");
            var used = ImmutableArray<string>.Empty;
            var usedElapsed = TimeSpan.Zero;
            ImmutableArray<MeshWeaver.Mesh.DependencyEdge> otherEdges = [];
            if (options.DependencyEdges)
            {
                phase.Restart();
                used = [.. compilation.GetUsedAssemblyReferences()
                    .Select(r => r is PortableExecutableReference { FilePath: { } file }
                        ? Path.GetFileNameWithoutExtension(file)
                        : r.Display ?? string.Empty)
                    .Where(n => n.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(n => n, StringComparer.Ordinal)];
                usedElapsed = phase.Elapsed;
                sink.Info($"[{name}] phase: used assembly references {phase.ElapsedMilliseconds} ms "
                          + $"({used.Length} used of {compilation.References.Count()})");

                // The PLATFORM, PACKAGE and DYNAMIC edges (Doc/Architecture/DependencyGraph). The
                // in-tree projects and prebuilt siblings are the modules — WriteDependencyEdges owns
                // those Module edges — and the shelf's files are the packages. Platform and package
                // edges are read off the EMITTED assembly's AssemblyRef/TypeRef tables (no second
                // binding pass); the dynamic scan binds only the candidate invocations its
                // syntactic prefilter keeps.
                phase.Restart();
                // The shelf is FLAT: a file's path carries no package, so the owner comes from the
                // shelf's deps.json (the package whose own assemblies name it), falling back to the
                // declared package that brought the file in when no package claims it.
                var packageIdByFile = shelfResolutions
                    .SelectMany(r => r.ReferenceFiles.Select(file => (File: file, Declared: r.PackageId)))
                    .GroupBy(x => x.File, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(
                        g => g.Key,
                        g => shelf?.OwnerOf(Path.GetFileNameWithoutExtension(g.Key)) ?? g.First().Declared,
                        StringComparer.OrdinalIgnoreCase);
                var classes = DependencyReferenceClasses.Of(
                    compilation.References,
                    [.. dependencies.Select(d => d.AssemblyPath), .. graph.PrebuiltReferences.Values],
                    packageIdByFile);
                var referenceEdges = DependencyEdgeExtraction.EmittedReferenceEdges(compilation, artifact.DllPath, classes);
                var dynamicEdges = DynamicBindingExtraction.Extract(compilation, compilation.SyntaxTrees, classes);
                otherEdges = [.. referenceEdges, .. dynamicEdges];
                sink.Info($"[{name}] phase: platform/package/dynamic edges {phase.ElapsedMilliseconds} ms "
                          + $"({otherEdges.Count(e => e.Kind == MeshWeaver.Mesh.DependencyEdgeKinds.Platform)} platform, "
                          + $"{otherEdges.Count(e => e.Kind == MeshWeaver.Mesh.DependencyEdgeKinds.Package)} package, "
                          + $"{dynamicEdges.Count} dynamic)");
            }
            return new ProjectResult(model.ProjectPath, model.AssemblyName, clock.Elapsed,
                model.CompileItems.Length, 0, warnings, artifact.DllPath, [], null)
            {
                ExtensionGeneratedSources = extensionGenerated,
                ResourceCount = model.EmbeddedResources.Length,
                Rides = privateClosure.Rides,
                NativeRides = privateClosure.Natives,
                UsedReferences = used,
                UsedReferencesElapsed = usedElapsed,
                OtherEdges = otherEdges,
            };
        }
        catch (CompilationException ex)
        {
            // Body-level compile errors surface HERE now (the emit is the single body pass); the
            // message already carries every formatted diagnostic.
            sink.Error($"[{name}] RED — {ex.Message}");
            return new ProjectResult(model.ProjectPath, model.AssemblyName, clock.Elapsed,
                model.CompileItems.Length, 1, warnings, null, [], ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sink.Error($"[{name}] RED — emit failed: {ex.Message}");
            return new ProjectResult(model.ProjectPath, model.AssemblyName, clock.Elapsed,
                model.CompileItems.Length, 1, warnings, null, [], $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// The project's <c>&lt;EmbeddedResource&gt;</c> items as Roslyn resource descriptions.
    ///
    /// <para>🚨 <c>isPublic: true</c>, and it is not a preference. Every resource the real SDK
    /// emits carries <c>ManifestResourceAttributes.Public</c> — measured by reading the
    /// <c>ManifestResource</c> table out of a probe assembly the SDK built. A private resource is
    /// invisible to <c>Assembly.GetManifestResourceStream</c> from outside the assembly, which is
    /// the same silent null the manifest NAME rules exist to prevent.</para>
    ///
    /// <para>The stream is opened lazily, by Roslyn, during the emit — so a file that vanishes
    /// between evaluation and emit fails the emit rather than embedding zero bytes.</para>
    /// </summary>
    /// <param name="model">The evaluated project.</param>
    /// <returns>One description per resource, in declaration order.</returns>
    private static ImmutableArray<ResourceDescription> ManifestResources(ProjectFile.Model model) =>
    [
        .. model.EmbeddedResources.Select(resource => new ResourceDescription(
            resource.ManifestName, () => File.OpenRead(resource.Path), isPublic: true)),
    ];

    /// <summary>What <see cref="EmitStaticAssets"/> produced, or why it refused.</summary>
    /// <param name="Summaries">The extensions' asset phrases (<c>2 JS module(s)</c>), for the OK line.</param>
    /// <param name="Refusal">Non-null when the project's asset set cannot be reproduced.</param>
    private sealed record StaticAssetResult(ImmutableArray<string> Summaries, string? Refusal);

    /// <summary>
    /// The static-asset half of the module, in the order
    /// <see href="/Doc/Architecture/ModuleStaticAssets">the architecture page</see> numbers it:
    /// <b>kind 1</b>, the project's own <c>wwwroot/**</c>, copied verbatim here; then whatever each
    /// build extension's inputs imply (a GUI extension's collocated JS modules or stylesheet
    /// aggregate, say), written beside it. The packer sweeps <c>wwwroot/</c> into the bundle's
    /// <c>staticAssets</c>, the landing writes it module-relative, and the host mounts it at
    /// <c>_content/&lt;Name&gt;/…</c>.
    ///
    /// <para>🚨 An extension's assets are COMPUTED: they do not exist under the project's
    /// <c>wwwroot/</c>, so a directory walk cannot see them and every producer of a module bundle has
    /// to reproduce them — a missing one is a pack that loads and renders unstyled or 404s in a
    /// browser (#2221, #2384). An extension's refusal is therefore RED, never a warning.</para>
    ///
    /// <para>🚨 <b>And a PACKAGE's assets are a fourth producer obligation.</b> A
    /// <c>PackageReference</c> to a Razor class library (<c>Radzen.Blazor</c>) carries its own
    /// <c>_content/&lt;PackageId&gt;/…</c>, which <c>dotnet publish</c> lays at
    /// <c>wwwroot/_content/&lt;PackageId&gt;/</c> and the host lane serves from there when the host does
    /// not provide the package. This builder runs no NuGet: a package resolved from the
    /// module-libraries shelf brings its assets from the shelf's own
    /// <see cref="ModuleLibrariesShelf.StaticWebAssetRoot"/>, and they are copied here beside the
    /// package's assemblies that ride. Without that, the Radzen view pack loaded, self-requested
    /// <c>_content/Radzen.Blazor/Radzen.Blazor.js</c>, got a 404 and drew every chart empty.</para>
    /// </summary>
    private static StaticAssetResult EmitStaticAssets(
        string outputDirectory, ProjectFile.Model model, ImmutableArray<LoadedBuildExtension> extensions,
        ModuleLibrariesShelf? shelf, IReadOnlyList<ModuleLibrariesShelf.Resolution> shelfResolutions,
        Sink sink, string name)
    {
        var projectDirectory = Path.GetDirectoryName(model.ProjectPath)!;
        var wwwroot = Path.Combine(projectDirectory, "wwwroot");
        var target = Path.Combine(outputDirectory, "wwwroot");
        if (Directory.Exists(wwwroot))
        {
            foreach (var file in Directory.GetFiles(wwwroot, "*", SearchOption.AllDirectories))
            {
                var destination = Path.Combine(target, Path.GetRelativePath(wwwroot, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
            }
            sink.Info($"[{name}] static assets: wwwroot/ copied "
                + $"({Directory.GetFiles(wwwroot, "*", SearchOption.AllDirectories).Length} file(s))");
        }

        var summaries = ImmutableArray.CreateBuilder<string>();
        foreach (var loaded in extensions)
        {
            if (!model.Extensions.TryGetValue(loaded.Extension.Name, out var contribution))
                continue;
            var outcome = contribution.EmitAssets(target, line => sink.Info($"[{name}] {line}"));
            if (outcome.Refusal is not null)
                return new StaticAssetResult([], outcome.Refusal);
            if (outcome.Summary.Length > 0)
                summaries.Add(outcome.Summary);
        }

        // The PACKAGES' assets: every shelf package of this module's closure that ships
        // `_content/<PackageId>/…`, copied to the path the SDK's publish would have laid it at.
        if (shelf is not null && shelfResolutions.Count > 0)
        {
            var packageFiles = 0;
            var packages = shelfResolutions
                .SelectMany(r => r.StaticAssetPackages)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToImmutableArray();
            // 🚨 The PROJECT wins a conflict, as it does under `dotnet publish` (an app's own
            // wwwroot file takes precedence over a library's asset at the same route): a file the
            // project's own wwwroot put at wwwroot/_content/<Package>/… is never replaced here.
            var projectOwned = Directory.Exists(wwwroot)
                ? Directory.GetFiles(wwwroot, "*", SearchOption.AllDirectories)
                    .Select(f => Path.GetFullPath(Path.Combine(target, Path.GetRelativePath(wwwroot, f))))
                    .ToHashSet(StringComparer.Ordinal)
                : [];
            foreach (var package in packages)
            {
                var assets = shelf.StaticWebAssetsOf(package);
                var copied = 0;
                foreach (var relative in assets)
                {
                    var destination = Path.GetFullPath(Path.Combine(
                        target, ModuleLibrariesShelf.ContentFolder, package, relative.Replace('/', Path.DirectorySeparatorChar)));
                    if (projectOwned.Contains(destination))
                    {
                        sink.Info($"[{name}] static assets: _content/{package}/{relative} is the project's own "
                            + "file — it takes precedence over the package's, as under dotnet publish");
                        continue;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    // overwrite: a rebuild into the same output directory replaces the previous copy.
                    File.Copy(shelf.StaticWebAssetFileFor(package, relative), destination, overwrite: true);
                    copied++;
                }
                packageFiles += copied;
                sink.Info($"[{name}] static assets: _content/{package}/ from the module-libraries shelf "
                    + $"({copied} file(s))");
            }
            if (packageFiles > 0)
                summaries.Add($"{packageFiles} package asset(s) of {packages.Length} package(s)");
            // 🚨 A shelf `_content/<X>/` folder no shelf package is named X: the package overrode its
            // static-web-assets BasePath, so its assets cannot be attributed to the package that
            // owns them and would not ride. Named, never silently dropped.
            foreach (var orphan in shelf.UnclaimedStaticWebAssetFolders)
                sink.Warn($"[{name}] static assets: the module-libraries shelf carries "
                    + $"{ModuleLibrariesShelf.StaticWebAssetRoot}/{orphan}/, but no package on the shelf is named "
                    + $"'{orphan}' (a package that overrides its static-web-assets BasePath) — those assets "
                    + "cannot be attributed to a package and ride no module.");
            // 🚨 NAMED, never assumed: a shelf published without the static-web-assets pipeline
            // (a plain Microsoft.NET.Sdk project) cannot say whether a package ships assets at all,
            // and a view pack resolving a package from it is exactly the shape that shipped the
            // Radzen pack without Radzen.Blazor.js. A view pack is a Razor/Web-SDK project or one
            // that ships assets of its own — a pack whose ONLY assets would be its packages' is the
            // first case, so the SDK, not the presence of assets, is what decides.
            var viewPack = model.Sdk.StartsWith("Microsoft.NET.Sdk.Razor", StringComparison.OrdinalIgnoreCase)
                || model.Sdk.StartsWith("Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase)
                || Directory.Exists(target);
            if (packageFiles == 0 && !shelf.HasStaticWebAssetPipeline && viewPack)
                sink.Warn($"[{name}] static assets: this view pack resolves "
                    + string.Join(", ", shelfResolutions.Select(r => r.PackageId))
                    + $" from the module-libraries shelf at {shelf.Directory}, which was published WITHOUT the "
                    + "static-web-assets pipeline (no *.staticwebassets.endpoints.json, no "
                    + $"{ModuleLibrariesShelf.StaticWebAssetRoot}/) — any _content/<Package>/ those packages ship "
                    + "cannot ride this bundle and will 404 in the browser. Publish the shelf project with "
                    + "Sdk=\"Microsoft.NET.Sdk.Razor\" (Doc/Architecture/ModuleStaticAssets).");
        }
        return new StaticAssetResult(summaries.ToImmutable(), null);
    }

    /// <summary>
    /// The file, beside the built module, that names every non-framework assembly riding the
    /// bundle — its PRIVATE CLOSURE, sourced from the image's <c>/app</c> and the module-libraries
    /// shelf. 🚨 It is the PROVENANCE the lane's inspection keys on: a container bundle may carry
    /// a non-MeshWeaver assembly ONLY when this manifest names it — anything else still means the
    /// closure cannot be accounted for and the pack must fail. (The name predates the widening
    /// from "shelf rides" to "the whole private closure", MeshWeaver.Plugins#1043; it is kept
    /// because pinned caller workflows read it by name.)
    /// </summary>
    public const string ShelfManifestName = "module-libs.txt";

    /// <summary>
    /// The file, beside the built module, that names every NATIVE payload riding the bundle
    /// (#4126) — one module-relative <c>runtimes/&lt;rid&gt;/native/&lt;file&gt;</c> path per line.
    ///
    /// <para>🚨 A second manifest rather than more lines in <see cref="ShelfManifestName"/>,
    /// because the two are consumed differently and by different rules: the pack lane turns every
    /// line of that file into <c>--with &lt;file name&gt;</c>, and <c>--with</c> REFUSES a path
    /// component by design (a flat closure has no place for one). A native is declared with
    /// <c>--with-native</c>, which requires exactly the opposite — the path, because the path is
    /// what the loader probes. Mixing them would make the pack lane's loop wrong for one of the
    /// two whichever way it was written.</para>
    ///
    /// <para>Written ONLY when there are natives, so its ABSENCE means "this module ships none",
    /// the same statement the packer makes by omitting the manifest's <c>nativeAssets</c>.</para>
    /// </summary>
    public const string NativeManifestName = "module-natives.txt";

    /// <summary>
    /// Copies a module's private closure beside it and writes <see cref="ShelfManifestName"/>. The
    /// rides were derived from the image's and the shelf's own deps.json records
    /// (<see cref="PrivateClosure.Derive"/>), so the bundle's closure stays complete BY RECORD —
    /// the property the lane's no-extra-refs stance protects.
    /// </summary>
    private static void EmitPrivateClosure(
        string outputDirectory, string moduleName,
        ImmutableArray<PrivateClosure.Ride> rides,
        ImmutableArray<PrivateClosure.NativeRide> natives, Sink sink)
    {
        if (!Directory.Exists(outputDirectory))
            return;
        EmitNativeClosure(outputDirectory, moduleName, natives, sink.Info, sink.Warn);
        if (rides.IsEmpty)
            return;
        var manifest = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ride in rides)
        {
            var fileName = Path.GetFileName(ride.SourcePath);
            if (fileName.Equals(moduleName + ".dll", StringComparison.OrdinalIgnoreCase))
                continue;
            File.Copy(ride.SourcePath, Path.Combine(outputDirectory, fileName), overwrite: true);
            manifest.Add(fileName);
        }
        if (manifest.Count == 0)
            return;
        File.WriteAllLines(Path.Combine(outputDirectory, ShelfManifestName), manifest);
        sink.Info($"[{moduleName}] private closure: {manifest.Count} assembl(y|ies) beside the module "
            + $"({ShelfManifestName} is the provenance the pack inspection keys on)");
    }

    /// <summary>
    /// The line every <c>build-project</c> run prints once, before it builds anything, stating that
    /// the uncarried-asset refusal is ARMED (#4445). The shared lane
    /// (<c>node-repo-module-pack.yml</c>) asserts it in the workspace-build log, so a tester that
    /// stopped refusing turns the lane RED instead of passing over what it no longer checks.
    /// </summary>
    internal static string UncarriedRefusalEnforcedLine =>
        $"uncarried-asset refusal — ENFORCED for bundle target RID {ModuleBundleTarget.Rid} (#4445)";

    /// <summary>
    /// 🚨 REFUSES the module when its private closure declares an asset for the bundle's TARGET
    /// RID that this lane does not carry (#4367, #4445). Each finding is one ERROR line, in the
    /// SAME words the SDK lane's module-pack refuses on, plus the step this lane offers
    /// (<see cref="NativeContributions.ContainerRemedy"/>). Armed on two stable measured waves
    /// once the finding was scoped to the target RID: the only findings those waves printed were
    /// for <c>win</c>, which is now information (<see cref="PrivateClosure.Result.NotTargeted"/>).
    /// A separate method, and a delegate rather than the sink, so the refusal is pinnable without a
    /// build.
    /// </summary>
    /// <param name="moduleName">The module's name, for the log line.</param>
    /// <param name="closure">The derived private closure.</param>
    /// <param name="error">Where a finding goes (the build sink's error channel).</param>
    /// <returns>The project's failure text, or null when nothing is refused.</returns>
    internal static string? RefuseUncarried(
        string moduleName, PrivateClosure.Result closure, Action<string> error)
    {
        if (closure.Uncarried.IsEmpty)
            return null;
        foreach (var finding in closure.Uncarried)
            error($"[{moduleName}] private closure: {finding}");
        return $"{closure.Uncarried.Length} declared asset(s) for the bundle target RID "
            + $"{ModuleBundleTarget.Rid} that this lane does not carry — a module that lands without "
            + "an asset its own dependency graph declares faults at first use (#4367, #4445)";
    }

    /// <summary>
    /// Lays the module's NATIVE payloads out UNDER the built module, at the exact path the loader
    /// probes, and writes <see cref="NativeManifestName"/> beside them (#4126).
    ///
    /// <para>🚨 The layout, not a flat copy: <c>ModuleNativeAssets</c> composes its probe from
    /// <c>runtimes/&lt;rid&gt;/native/&lt;file&gt;</c> and has no recursive walk, and the packer,
    /// the bundle reader and the landing all enforce the same four segments
    /// (<c>NuGetPackageWriter.IsModuleNativeLayout</c>) — so a file laid anywhere else would be
    /// carried by nothing downstream even if it were copied here.</para>
    ///
    /// <para>The manifest is the PROVENANCE, the same role <see cref="ShelfManifestName"/> plays
    /// for the flat closure: the pack lane turns each line into <c>--with-native</c>, so a payload
    /// this builder did not derive cannot reach a bundle.</para>
    /// </summary>
    /// <param name="outputDirectory">The pack input — the built module's folder.</param>
    /// <param name="moduleName">The module's name, for the log lines.</param>
    /// <param name="natives">The derived native rides.</param>
    /// <param name="info">Where an ordinary line goes (the build sink).</param>
    /// <param name="warn">Where a refusal goes. Two delegates rather than the sink itself so the
    /// layout — which is the whole contract here — is pinnable without a build.</param>
    /// <returns>The module-relative paths actually laid out, in ordinal order.</returns>
    internal static ImmutableArray<string> EmitNativeClosure(
        string outputDirectory, string moduleName,
        ImmutableArray<PrivateClosure.NativeRide> natives,
        Action<string> info, Action<string> warn)
    {
        if (natives.IsEmpty)
            return [];
        var manifest = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var native in natives)
        {
            // Belt and braces: the derivation already filtered on this predicate, and it is the
            // one that keeps a path from resolving outside the module directory.
            if (!NuGetPackageWriter.IsModuleNativeLayout(native.RelativePath))
            {
                warn($"[{moduleName}] native '{native.RelativePath}' is not the layout the "
                    + "module loader probes (runtimes/<rid>/native/<file>) — not laid out");
                continue;
            }
            var destination = Path.Combine(
                outputDirectory, native.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(native.SourcePath, destination, overwrite: true);
            manifest.Add(native.RelativePath);
        }
        if (manifest.Count == 0)
            return [];
        File.WriteAllLines(Path.Combine(outputDirectory, NativeManifestName), manifest);
        info($"[{moduleName}] private closure: {manifest.Count} native payload(s) under the "
            + $"module ({NativeManifestName} is the provenance the pack lane declares them from): "
            + string.Join(", ", manifest));
        return [.. manifest];
    }

    /// <summary>
    /// The projects reachable from <paramref name="entryPath"/> over IN-TREE
    /// <c>ProjectReference</c> edges, the entry first. One walk, used for both the entry's closure
    /// manifest and the union its bundle's private closure is taken over.
    /// </summary>
    private static List<string> InTreeClosure(Graph graph, string entryPath)
    {
        var reachable = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var walkStack = new Stack<string>();
        walkStack.Push(entryPath);
        while (walkStack.Count > 0)
        {
            var current = walkStack.Pop();
            if (!seen.Add(current) || !graph.Models.ContainsKey(current)) continue;
            reachable.Add(current);
            foreach (var dep in graph.DependenciesOf(current))
                walkStack.Push(dep);
        }
        return reachable;
    }

    /// <summary>How many resource names a build lists before it counts the rest instead.</summary>
    internal const int MaxListedResources = 25;

    /// <summary>Sentinel path for the synthesized implicit-usings document.</summary>
    internal const string GlobalUsingsPath = "__implicit_usings__.cs";

    /// <summary>Sentinel path for the synthesized assembly-info document.</summary>
    internal const string AssemblyInfoPath = "__assembly_info__.cs";

    /// <summary>
    /// The generated <c>&lt;Project&gt;.AssemblyInfo.cs</c>, as the SDK's <c>WriteCodeFragment</c>
    /// task writes it: one fully-qualified <c>[assembly: …]</c> per attribute, arguments as C#
    /// string literals.
    /// </summary>
    /// <param name="attributes">What <c>GetAssemblyAttributes</c> collected.</param>
    /// <returns>The source text.</returns>
    internal static string RenderAssemblyInfo(ImmutableArray<ProjectFile.AssemblyAttributeSpec> attributes)
    {
        var text = new StringBuilder("// <auto-generated/> — the SDK's GenerateAssemblyInfo, without MSBuild.\n");
        foreach (var attribute in attributes)
        {
            text.Append("[assembly: global::").Append(attribute.TypeName).Append('(');
            // 🚨 FormatLiteral, never string concatenation. A Description carrying a quote, a
            // backslash or a newline — and these repos' Description properties carry all three —
            // would otherwise produce source that does not parse, or worse, parses differently.
            text.AppendJoin(", ", attribute.Arguments.Select(a => SymbolDisplay.FormatLiteral(a, quote: true)));
            text.Append(")]\n");
        }
        return text.ToString();
    }

    /// <summary>
    /// The doc-COMPLETENESS warning family — the one csc raises only when <c>/doc</c> is on. Kept
    /// as a named list beside the compile so the distinction from doc-QUALITY is legible rather
    /// than three magic ids in a condition.
    /// </summary>
    internal static readonly ImmutableArray<string> DocCompletenessDiagnostics =
        ["CS1591", "CS1573", "CS1712"];

    /// <summary>
    /// <see cref="EmitPipeline"/>'s emit names the XML doc for a dynamic NodeType
    /// (<c>DynamicNode_&lt;name&gt;.xml</c>). A project's doc file is <c>&lt;AssemblyName&gt;.xml</c>
    /// beside the DLL, and a project that did not ask for one gets none.
    /// </summary>
    private static void NameTheDocumentationFile(string outputDirectory, ProjectFile.Model model)
    {
        var emitted = Path.Combine(outputDirectory, $"DynamicNode_{model.AssemblyName}.xml");
        if (!File.Exists(emitted))
            return;
        if (!model.GenerateDocumentationFile)
        {
            File.Delete(emitted);
            return;
        }
        var target = Path.Combine(outputDirectory, $"{model.AssemblyName}.xml");
        File.Move(emitted, target, overwrite: true);
    }

    /// <summary>
    /// The deterministic path map for one build (#9292): the output root to <c>/_out/</c> and the source
    /// root to <c>/_/</c>, the more specific prefix first (an output directory inside the checkout must
    /// not be mapped as source). Each key ends in a directory separator so a sibling directory that
    /// merely shares a prefix (<c>/ws</c> vs <c>/ws2</c>) is never mapped.
    /// </summary>
    internal static ImmutableArray<KeyValuePair<string, string>> WorkspacePathMap(string sourceRoot, string workRoot)
    {
        static string Dir(string path) =>
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) + Path.DirectorySeparatorChar;
        var map = new List<KeyValuePair<string, string>>();
        if (!string.IsNullOrEmpty(workRoot))
            map.Add(new(Dir(workRoot), "/_out/"));
        if (!string.IsNullOrEmpty(sourceRoot))
            map.Add(new(Dir(sourceRoot), "/_/"));
        return [.. map.OrderByDescending(e => e.Key.Length)];
    }

    private static string Render(Diagnostic diagnostic)
    {
        var location = diagnostic.Location;
        if (!location.IsInSource)
            return $"{diagnostic.Id} {diagnostic.Severity}: {diagnostic.GetMessage()}";
        var span = location.GetLineSpan();
        var file = span.Path switch
        {
            GlobalUsingsPath => "(implicit usings)",
            AssemblyInfoPath => "(generated assembly info)",
            _ => span.Path,
        };
        return $"{file}({span.StartLinePosition.Line + 1},{span.StartLinePosition.Character + 1}): "
               + $"{diagnostic.Severity.ToString().ToLowerInvariant()} {diagnostic.Id}: {diagnostic.GetMessage()}";
    }

    private static void Print(TextWriter output, Report report)
    {
        output.WriteLine();
        output.WriteLine($"build-project — {report.Projects.Length} project(s) in {report.Wall.TotalSeconds:F1}s "
                         + $"against {report.AppDirectory} (platform {report.PlatformAssemblyVersion})");
        foreach (var project in report.Projects)
        {
            var result = project.Result;
            var verdict = project.Outcome switch
            {
                Cascade.NodeOutcome.Green => "ok  ",
                Cascade.NodeOutcome.Blocked => "skip",
                _ => "FAIL",
            };
            output.WriteLine(
                $"  {verdict} {Path.GetFileNameWithoutExtension(project.Id)}"
                + (result is null
                    ? $" — {(project.BlockedBy is { } b ? $"blocked by {Path.GetFileNameWithoutExtension(b)}" : project.Error)}"
                    : $" — {result.SourceCount} source(s), {result.Errors} error(s), {result.Warnings} warning(s), "
                      + $"{result.Elapsed.TotalMilliseconds:F0} ms"
                      + (result.Failure is { } f ? $" — {f}" : "")));
        }
        output.WriteLine(report.ExitCode == 0 ? "build-project: GREEN" : "build-project: RED");
    }

    // ── the streaming sink ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Every line this build produces, in the order it was produced: appended to an
    /// <see cref="ActivityLog"/> (the primary record — <see cref="ActivityCategory.Compilation"/>,
    /// <see cref="LogMessage"/>) and pushed to the caller's observer the same instant. The console
    /// writer is a rendering of that stream, which is why nothing is batched to the end.
    /// </summary>
    private sealed class Sink
    {
        private readonly Options _options;
        private readonly Lock _gate = new();
        private ActivityLog _log = new(ActivityCategory.Compilation);

        internal Sink(Options options)
        {
            _options = options;
            Logger = new SinkLogger(this);
        }

        /// <summary>The same stream, as an <see cref="ILogger"/> — what the platform's generator
        /// pipeline logs to, so a generator that fails to load says so in this build's log rather
        /// than nowhere.</summary>
        internal ILogger Logger { get; }

        internal void Info(string text) => Append(text, LogLevel.Information);

        internal void Warn(string text) => Append(text, LogLevel.Warning);

        internal void Error(string text) => Append(text, LogLevel.Error);

        private void Append(string text, LogLevel level)
        {
            var message = new LogMessage(text, level) { CategoryName = nameof(ProjectBuild) };
            lock (_gate)
            {
                _log = _log.Append(message);
            }
            _options.Log?.OnNext(message);
            _options.Output.WriteLine(
                $"{message.Timestamp:HH:mm:ss.fff} [T{Environment.CurrentManagedThreadId:D3}] "
                + $"{(level == LogLevel.Information ? "" : level.ToString().ToLowerInvariant() + ": ")}{text}");
        }

        /// <summary>
        /// The <see cref="ILogger"/> face of the sink. Everything the platform's generator pipeline
        /// logs lands in the same ordered stream as the diagnostics, which is the point: a
        /// generator that could not be loaded is a build fact, not a debug detail.
        /// </summary>
        private sealed class SinkLogger(Sink sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (!IsEnabled(logLevel)) return;
                var text = formatter(state, exception);
                if (exception is not null) text += $" — {exception.GetType().Name}: {exception.Message}";
                sink.Append(text, logLevel);
            }
        }

        internal ActivityLog Seal(bool green)
        {
            lock (_gate)
            {
                _log = green
                    ? _log with { Status = ActivityStatus.Succeeded }
                    : _log with { Status = ActivityStatus.Failed };
                _options.Log?.OnCompleted();
                return _log;
            }
        }
    }
}
