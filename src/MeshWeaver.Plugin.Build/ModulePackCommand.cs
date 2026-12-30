using System.Text.Json;
using System.Text.RegularExpressions;
using MeshWeaver.Compiler;
using MeshWeaver.Plugin.Packaging;

namespace MeshWeaver.Plugin.Build;

/// <summary>
/// The <c>module-pack</c> mode (#1664 Slice B): produces a MODULE bundle from a built module
/// project's output.
///
/// <para><b>Reusable from any node repo by design.</b> The maintainer's constraint on the bundle
/// lane is that SocialMedia (and every other satellite repo that owns a module) drives the same
/// packer the platform does — so this is a plain dotnet-tool invocation over a build output folder,
/// with no assumption about which repo's CI is calling:</para>
///
/// <code>
/// dotnet run --project src/MeshWeaver.Plugin.Build -- module-pack ./artifacts/modules/MeshWeaver.Social \
///     --plugin SocialMedia --package-version 1.2.0 --min-mesh-version 3.0.0 --out ./artifacts/bundles
/// </code>
///
/// <para><b>The closure is an explicit statement, never a scrape.</b> A publish output contains the
/// whole app closure — framework assemblies included — and bundling those would ship the platform
/// inside a module (and shadow it at the consumer, which is exactly what
/// <c>ModuleLandingService</c> refuses). So the bundle carries <c>&lt;name&gt;.dll</c> (+
/// <c>.pdb</c> when present) plus ONLY the files the caller names with <c>--with</c> — mirroring
/// the modules/&lt;Name&gt;/ layout rule that for most modules the DLL alone is the closure.</para>
///
/// <para><b>The consumer's LANDING gate is the <c>minMeshVersion</c> FLOOR, not an MVID.</b> A
/// module is a plain assembly binding by simple name; its contract is API compatibility, so the
/// bundle records the platform floor the module requires (absent = no constraint) and the consumer
/// lands anything whose floor it satisfies — one bundle serves every compatible platform build, and
/// nothing needs rebundling per CI build. MVID equality is still never a landing gate here.</para>
///
/// <para>🚨 <b>But the framework identity is REQUIRED, and a bundle that cannot state one is not
/// written at all</b> (#3211). It stopped being diagnostic the moment #3154 merged: a module's
/// version encodes its CONTENT only, so a rebuild of unchanged source against a new platform
/// republishes under the SAME version, and <c>ModuleUpdateDecision.Decide</c> now compares
/// <b>(version, framework identity)</b> to tell that rebuild from a no-op. A bundle stating no
/// identity puts every consumer of it permanently in the skip-and-say-so branch — the comparison
/// exists with nothing to compare, which is Plugins#931 arriving from the producing end. So the
/// identity of the anchor assembly (<c>MeshWeaver.Compiler.dll</c>, #1707) is resolved from
/// <c>--framework-mvid</c> or <c>--graph-dll</c>, and its absence is an exit-2 naming both, where
/// it used to be a warning and an omitted field.</para>
/// </summary>
public static class ModulePackCommand
{
    /// <summary>The CLI verb.</summary>
    public const string Verb = "module-pack";

    // 🚨 These values flow into FILE PATHS (the entry-DLL probe, the closure entries, the output
    // bundle name) and into the bundle manifest, so they are validated to a safe shape before any
    // path is composed — "../evil" as a module name must be a clear exit-2, never a probe outside
    // the module folder or a bundle written somewhere surprising.

    /// <summary>Assembly-/package-id shape: dot-separated segments of letters, digits, '_' and
    /// '-'. No path separators, no empty segments, so no "." / ".." / traversal by construction.</summary>
    private static readonly Regex IdentifierShape =
        new(@"^[A-Za-z0-9_-]+(\.[A-Za-z0-9_-]+)*$", RegexOptions.Compiled);

    /// <summary>SemVer-ish shape: numeric core (2–4 parts, matching what manifests carry) with
    /// optional pre-release / build-metadata tail. Path separators are impossible here.</summary>
    /// <summary>A revision identifier's shape: one token of letters, digits, '.', '_' and '-' — a
    /// git sha, normally the full 40-character one, but deliberately not constrained to hex: the
    /// field is the PRODUCER's statement of its own revision, and a producer need not be git.</summary>
    private static readonly Regex RevisionShape =
        new(@"^[0-9A-Za-z][0-9A-Za-z._-]{0,127}$", RegexOptions.Compiled);

    private static readonly Regex Sha256Shape =
        new(@"^[0-9a-f]{64}\z", RegexOptions.Compiled);

    private static readonly Regex VersionShape =
        new(@"^\d+(\.\d+){1,3}(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$", RegexOptions.Compiled);

    private static bool Invalid(string what, string? value, Regex shape, string constraint)
    {
        if (value is not null && shape.IsMatch(value))
            return false;
        Console.Error.WriteLine($"error: {what} '{value}' is invalid — {constraint}");
        return true;
    }

    /// <summary>Which of the platform-shipped witness's three readings answered, in words a pack
    /// log can be read by. The evidence path travels beside it, so a drop names a file.</summary>
    private static string Describe(PlatformShipping how) => how switch
    {
        PlatformShipping.ApplicationClosure => "in its app closure",
        PlatformShipping.SurfaceManifest => "named by its surface manifest",
        PlatformShipping.SeededModule => "seeded under modules/<Name>/",
        _ => how.ToString(),
    };

    /// <summary>
    /// Reads <c>content.includeSource</c> off the package's ROOT node (<c>index.json</c>) — the
    /// package's own declaration of whether its C# ships.
    ///
    /// <para>Read as JSON rather than through <c>PluginContent</c>: that type is defined by the
    /// Store package in the plugins repo and compiled ON A MESH, so this tool cannot reference it.
    /// One property by name is the whole coupling.</para>
    ///
    /// <para>Absent root, unreadable root, or absent property all mean FALSE. A publishing decision
    /// with an IP consequence must not be something a malformed file can turn on.</para>
    /// </summary>
    private static bool ReadIncludeSourceFromRoot(string contentDirectory)
    {
        var root = Path.Combine(contentDirectory, "index.json");
        if (!File.Exists(root))
            return false;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(root));
            return document.RootElement.TryGetProperty("content", out var content)
                   && content.TryGetProperty("includeSource", out var flag)
                   && flag.ValueKind is JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// What carries an asset the derivation could not (#4367) — in words for the pack log — or
    /// null when nothing does and the pack must refuse. See the gate in <see cref="Run"/>.
    /// </summary>
    private static string? CarrierOf(
        DepsClosure.UncarriedAsset asset, IReadOnlyList<string> named,
        IReadOnlyList<string> closure, IReadOnlyList<string> natives)
    {
        var nameComparer = asset.Kind == DepsClosure.UncarriedKind.UnprobedNative
            ? StringComparer.Ordinal
            : StringComparer.OrdinalIgnoreCase;
        // 🚨 The SAME comparer for both lookups. `--with` joins the closure only when no
        // case-insensitive match is already there, so a native `LIBODD.DLL` named beside a managed
        // `libodd.dll` never enters it — and an ignore-case lookup here would read the managed
        // file's bytes as the native's, passing a refusal whose asset never reaches the bundle.
        // Ordinal cannot miss a native that IS carried: one that entered via --with sits in the
        // closure under exactly the spelling it was named with.
        if (named.Contains(asset.FileName, nameComparer)
            && closure.Contains(asset.FileName, nameComparer))
            return $"--with {asset.FileName} (flat in the module folder)";
        if (asset.ProbedPath is { } probed && natives.Contains(probed, StringComparer.Ordinal))
            return $"the native payload at {probed}";
        return null;
    }

    /// <summary>Runs the command; returns the process exit code.</summary>
    public static int Run(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            Console.WriteLine("""
                usage: meshweaver-plugin-build module-pack <moduleOutputDir> [options]

                  <moduleOutputDir>           the built module's output folder (bin/Release/net11.0,
                                              a publish folder, or a curated modules/<Name>/ layout)
                  --module-name <name>        the module's entry-assembly name without extension
                                              (default: the folder name)
                  --content <dir>             the package's NODE DEFINITION tree (its index.json,
                                              NodeType nodes, markdown). Shipped verbatim so a
                                              consumer can use this package as an upstream WITHOUT
                                              cloning it. Omit for an assemblies-only bundle, which
                                              can stamp existing nodes but cannot stand in for the
                                              package.
                  --include-source [true|false]
                                              whether the C# SOURCE ships with the tree. DEFAULT
                                              FALSE, and the package decides: the root index.json's
                                              `content.includeSource`. This flag overrides it (for a
                                              tree with no root node). Source is needed only by a
                                              consumer that COMPILES against this package —
                                              `shared=@<pkg>/…` pulls these files into ITS
                                              compilation. A consumer that merely installs and runs
                                              needs the assemblies, which the bundle already carries.
                  --plugin <id>               the package id the bundle belongs to (default: the
                                              module name) — must match the repo's plugin folder
                  --package-version <v>       REQUIRED — the module package's released SemVer (the
                                              manifest.lock version); there is no default, because
                                              a bundle at an invented version collides with the
                                              repo's immutable release numbering
                  --min-mesh-version <v>      the platform FLOOR the module requires — the
                                              consumer's landing gate (API compatibility as a
                                              semver floor). Omit for no constraint; mirror the
                                              package's content.minMeshVersion when it declares one
                  --graph-dll <path>          the identity-anchor assembly the module was built
                                              against — MeshWeaver.Compiler.dll since #1707
                                              (default: <moduleOutputDir>/MeshWeaver.Compiler.dll;
                                              the flag name predates the anchor move). Its stamped
                                              identity (else MVID) becomes the bundle's
                                              frameworkMvid
                  --framework-mvid <id>       state the built-against framework identity DIRECTLY,
                                              for a build whose anchor assembly is not in the
                                              output folder (the container/MeshWeaverRefs lanes:
                                              the platform is the IMAGE, so the anchor is in the
                                              extracted /app, not beside the module). Wins over
                                              --graph-dll when both are given.
                                              🚨 ONE of these two must yield an identity: a bundle
                                              that cannot state what it was built against is
                                              REFUSED (exit 2), never written with the field
                                              omitted — #3154 compares it on every consumer's
                                              update decision, and an unstated one can never be
                                              healed from the serving side (#3211)
                  --source-commit <sha>       the PRODUCING REPOSITORY's commit these bytes were
                                              built from — recorded in the bundle manifest and
                                              carried to every consumer, which prints it on its
                                              [ModuleLoad] line (#4158). Optional: a bundle that
                                              states none records nothing and every consumer prints
                                              "(unrecorded)", which is the honest reading. 🚨 It is
                                              the commit THESE BYTES came from, never "the commit
                                              the run is on" — a lane that reuses an earlier run's
                                              content-addressed build must state the commit that
                                              BUILT them, or the field restates the very defect it
                                              exists to close.
                  --builder-inputs <sha256>   the hash of WHAT THE BUNDLE IS BUILT WITH: the module
                                              builder's sources and the inputs the producing
                                              repository declares — recorded in the manifest as
                                              builderInputs. Optional, and a record only: a bundle
                                              that states none says nothing about its builder
                  --with <fileName>           an additional closure file from <moduleOutputDir>
                                              (repeatable). <name>.dll is always included, and its
                                              .pdb rides along when present.
                  --with-native <path>        an additional LOADABLE NATIVE payload from
                                              <moduleOutputDir>, given as its module-relative path
                                              runtimes/<rid>/native/<file> (repeatable). 🚨 The
                                              opposite rule to --with, deliberately: --with refuses
                                              a path because the flat closure has no place for one,
                                              and this REQUIRES the path because the path is what
                                              the module loader probes — exactly four segments,
                                              nothing else. Use it on a lane that has no SDK
                                              deps.json to derive from (the container path, whose
                                              builder writes module-natives.txt); --deps-closure
                                              derives the same thing on the SDK path.
                  --own-platform <names>      semicolon-separated MeshWeaver.* assemblies that are
                                              MODULE-OWNED (their source lives in the module's own
                                              repo, not the platform) — the deps-closure walk
                                              bundles them instead of stopping: they are nowhere
                                              in /app, so a stop would ship a module that faults
                                              on its first sibling (Import's DataSetReader family)
                  --platform-app <dir>        the PLATFORM HOST's application directory (a portal
                                              image's extracted /app). Every MeshWeaver.* file the
                                              closure would carry is measured against what that
                                              host ACTUALLY ships — its app closure, its
                                              meshweaver-surface.manifest, and its seeded
                                              modules/<Name>/ lane — and a copy the host already
                                              has is DROPPED, one line each naming the evidence.
                                              🚨 This is the witness, not --own-platform: a name
                                              list drifts silently the moment a project moves in or
                                              out of the image, which is how 14 of 37 bundles came
                                              to carry a second build of an assembly the image
                                              seeds (#3732). A directory that is not a platform app
                                              is refused, never read as "ships nothing"
                  --deps-closure              derive the module's PRIVATE dependency closure from
                                              <name>.deps.json beside the entry DLL and bundle it:
                                              assemblies reachable from the module's own package
                                              references and NOT from its MeshWeaver.* references
                                              (those ship in the consumer's /app). Requires the
                                              module to be built with
                                              CopyLocalLockFileAssemblies=true so the files are in
                                              the output folder.
                                              🚨 A declared asset the derivation cannot carry — a
                                              RID-specific MANAGED assembly, or a native at a
                                              layout the loader does not probe — REFUSES the pack
                                              (exit 2) unless something named carries it: --with
                                              <its file name> (flattened into the module folder),
                                              or, for a native, --with-native
                                              runtimes/<rid>/native/<its file name>. Each refusal
                                              names the exact value (#4367)
                  --out <dir>                 where to write the bundle (default: current directory)
                """);
            return 0;
        }

        var moduleDirectory = Path.GetFullPath(args[0]);
        if (!Directory.Exists(moduleDirectory))
        {
            Console.Error.WriteLine($"error: module output directory not found: {moduleDirectory}");
            return 2;
        }

        var moduleName = Path.GetFileName(moduleDirectory.TrimEnd(Path.DirectorySeparatorChar));
        string? plugin = null;
        string? packageVersion = null;
        string? minMeshVersion = null;
        string? graphDll = null;
        string? statedFrameworkMvid = null;
        string? sourceCommit = null;
        string? builderInputs = null;
        var extras = new List<string>();
        var extraNatives = new List<string>();
        var ownPlatform = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? platformApp = null;
        var depsClosure = false;
        var outputDirectory = Environment.CurrentDirectory;

        string? contentDirectory = null;
        bool? includeSourceOverride = null;

        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--module-name" when i + 1 < args.Length:
                    moduleName = args[++i];
                    break;
                case "--plugin" when i + 1 < args.Length:
                    plugin = args[++i];
                    break;
                case "--package-version" when i + 1 < args.Length:
                    packageVersion = args[++i];
                    break;
                case "--min-mesh-version" when i + 1 < args.Length:
                    minMeshVersion = args[++i];
                    break;
                case "--graph-dll" when i + 1 < args.Length:
                    graphDll = Path.GetFullPath(args[++i]);
                    break;
                case "--framework-mvid" when i + 1 < args.Length:
                    statedFrameworkMvid = args[++i].Trim();
                    break;
                case "--source-commit" when i + 1 < args.Length:
                    sourceCommit = args[++i].Trim();
                    break;
                case "--builder-inputs" when i + 1 < args.Length:
                    builderInputs = args[++i];
                    break;
                case "--with" when i + 1 < args.Length:
                    extras.Add(args[++i]);
                    break;
                case "--with-native" when i + 1 < args.Length:
                    extraNatives.Add(args[++i]);
                    break;
                case "--own-platform" when i + 1 < args.Length:
                    ownPlatform.UnionWith(args[++i]
                        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    break;
                case "--platform-app" when i + 1 < args.Length:
                    platformApp = args[++i];
                    break;
                case "--deps-closure":
                    depsClosure = true;
                    break;
                case "--out" when i + 1 < args.Length:
                    outputDirectory = Path.GetFullPath(args[++i]);
                    break;
                case "--content" when i + 1 < args.Length:
                    contentDirectory = Path.GetFullPath(args[++i]);
                    break;
                // Bare `--include-source` means true; an explicit `--include-source false` wins.
                // Only CONSUMED as a value when it parses as a bool, so a following option is not
                // swallowed.
                case "--include-source":
                    if (i + 1 < args.Length && bool.TryParse(args[i + 1], out var explicitInclude))
                    {
                        includeSourceOverride = explicitInclude;
                        i++;
                    }
                    else
                    {
                        includeSourceOverride = true;
                    }

                    break;
                default:
                    Console.Error.WriteLine($"error: unrecognised argument '{args[i]}'");
                    return 2;
            }
        }

        plugin ??= moduleName;

        // 🚨 Required, no default: the version names an immutable release (manifest.lock /
        // <Module>/vX.Y.Z tag), and minting one here would fork the version namespace the repo's
        // tagging exists to keep single.
        if (string.IsNullOrWhiteSpace(packageVersion))
        {
            Console.Error.WriteLine(
                "error: --package-version is required (the module package's released SemVer — "
                + "its manifest.lock `version`)");
            return 2;
        }

        // Validate BEFORE composing a single path from these values (see the shapes above).
        const string identifierConstraint =
            "dot-separated segments of letters, digits, '_' and '-' (e.g. MeshWeaver.Social); "
            + "no path separators";
        const string versionConstraint =
            "a SemVer-shaped version (e.g. 1.2.0 or 1.2.0-rc1)";
        if (Invalid("--module-name", moduleName, IdentifierShape, identifierConstraint)
            || Invalid("--plugin", plugin, IdentifierShape, identifierConstraint)
            || Invalid("--package-version", packageVersion, VersionShape, versionConstraint)
            || (minMeshVersion is not null
                && Invalid("--min-mesh-version", minMeshVersion, VersionShape, versionConstraint)))
            return 2;

        var entryDll = Path.Combine(moduleDirectory, moduleName + ".dll");
        if (!File.Exists(entryDll))
        {
            Console.Error.WriteLine(
                $"error: entry assembly not found: {entryDll} — a module bundle without its entry "
                + "DLL could never load; check --module-name against the build output");
            return 2;
        }

        // ───────── THE BUILT-AGAINST FRAMEWORK IDENTITY — REQUIRED, and refused when absent ─────────
        // 🚨 #3211. This used to be diagnostic-and-optional: a missing anchor warned and the field
        // was omitted. #3154 made it an INPUT TO A DECISION on every installation — a module's
        // version encodes content only, so a rebuild of unchanged source against a new platform
        // republishes under the same version, and `ModuleUpdateDecision.Decide` now compares
        // (version, framework identity) to tell that rebuild from a no-op. A bundle that states no
        // identity parks every consumer of it in the skip-and-say-so branch FOREVER: unlike an
        // unknown on the landed side, which one fetch heals, an unstated SERVED identity can never
        // be healed downstream. So the blind spot is closed where it is created — a bundle that
        // cannot say what it was built against is not written at all.
        //
        // Two ways to state it, and the anchor is NEVER the module's own output: on the container /
        // MeshWeaverRefs lanes the platform IS the image, so MeshWeaver.Compiler.dll lives in the
        // extracted /app (measured on every one of MeshWeaver.Plugins' 34 bundles, 2026-09-03:
        // "built-against MVID (unrecorded)", both the sdk and the container path); where the
        // platform is built from source it is the platform build the pack tool was published from.
        // The guard below refuses a module-local anchor outright — see #3176 for why a copy beside
        // the module is both optional and wrong. ReadIdentity (not ReadMvid) so a CI-built anchor
        // records its stamped commit identity — the value the runtime actually compares (#1660 WS3).
        graphDll ??= Path.Combine(moduleDirectory, FrameworkIdentity.IdentityAssembly + ".dll");
        var frameworkMvid = statedFrameworkMvid;
        if (string.IsNullOrWhiteSpace(frameworkMvid) && File.Exists(graphDll))
        {
            // 🚨 THE ANCHOR IS A PROPERTY OF THE PLATFORM, NEVER OF THE MODULE'S OWN OUTPUT (#3176).
            // A copy of MeshWeaver.Compiler.dll sitting in the directory being packed is there for
            // one of two reasons, and BOTH make it the wrong assembly to read:
            //
            //   * the module's reference closure happens to reach it — in core it is reachable only
            //     through MeshWeaver.Graph or MeshWeaver.Compiler.Pipeline, so whether the anchor
            //     exists at all is an accident of what the module imports. MeshWeaver.AI and
            //     MeshWeaver.Markdown.Collaboration reach it; MeshWeaver.Maps (→ MeshWeaver.Layout)
            //     and MeshWeaver.Payments.Stripe (→ MeshWeaver.Mesh.Contract) do not, and packed RED
            //     on every core CD run of 2026-09-04 while the other two packed green.
            //   * and where it IS reached, it was REBUILT inside that module's own build, which
            //     carries -p:Version=<the module's package version>. That version flows to every
            //     transitively built platform project, so the identity assembly's MVID changes with
            //     it: measured on run 33874892203, one platform, one commit, two bundles, two
            //     identities — MeshWeaver.AI stated be27d0fb9ad54ae6a862bfa7aeb97c9b and
            //     MeshWeaver.Markdown.Collaboration stated d756b82e09804a11b0ea44d26233af6c.
            //
            // Reproduced locally: publishing one project twice, changing nothing but -p:Version,
            // moves MeshWeaver.Compiler.dll's MVID (914d015c… → 9b9fa234…). So a module-local anchor
            // states an identity that names no platform build any consumer can ever have landed —
            // #3154's (version, identity) comparison against a value that means nothing. Refused
            // where it is created; the caller names the platform's own copy instead.
            // CONTAINMENT, not directory equality: the shape this refuses is literally a nested one
            // — the CD error named '…/src/MeshWeaver.Maps/bin/Release/net11.0/publish/…' — so a
            // caller passing a deeper path under the module directory must be refused too, or the
            // guard would only catch the anchor sitting directly beside the entry DLL. The trailing
            // separator is what stops a sibling whose name merely starts the same ('/a/mod2' is not
            // inside '/a/mod'). Case-insensitive off Linux, where the filesystem is.
            var comparison = OperatingSystem.IsLinux()
                ? StringComparison.Ordinal
                : StringComparison.OrdinalIgnoreCase;
            var moduleRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(moduleDirectory))
                             + Path.DirectorySeparatorChar;
            if (Path.GetFullPath(graphDll).StartsWith(moduleRoot, comparison))
            {
                Console.Error.WriteLine(
                    $"error: the identity anchor '{graphDll}' is inside the module directory being "
                    + "packed, so it is the module's OWN build output rather than the platform's. "
                    + "The framework identity is a property of the platform build — one value for "
                    + "every module packed against it — but a copy beside the module exists only "
                    + "when that module's reference closure happens to reach "
                    + $"{FrameworkIdentity.IdentityAssembly}, and when it does it was rebuilt under "
                    + "that module's -p:Version, which changes its MVID. Either way the bundle would "
                    + "state an identity no consumer can match (#3176). Name the platform's own copy "
                    + $"with --graph-dll (the pinned image's extracted /app, or the platform build the "
                    + "pack tool was published from), or state it directly with --framework-mvid.");
                return 2;
            }
            frameworkMvid = FrameworkIdentity.ReadIdentity(graphDll);
        }
        if (string.IsNullOrWhiteSpace(frameworkMvid))
        {
            Console.Error.WriteLine(
                "error: the bundle would state no built-against framework identity, and a bundle "
                + "that cannot say which platform build produced its bytes is not publishable "
                + "(#3211). Every consumer compares it against what it has landed "
                + "(ModuleUpdateDecision, #3154), and an unstated one can never be healed from the "
                + "serving side — it makes every reconcile answer 'up to date, identity could not "
                + "be checked'. Provide ONE of: --framework-mvid <identity> (the platform's own "
                + "reading — use it when the platform is an IMAGE), or --graph-dll <path to "
                + $"{FrameworkIdentity.IdentityAssembly}.dll> for the platform this module was "
                + $"compiled against. Probed and not found: {graphDll}");
            return 2;
        }
        if (frameworkMvid.Any(char.IsWhiteSpace))
        {
            Console.Error.WriteLine(
                $"error: --framework-mvid '{frameworkMvid}' contains whitespace — the identity is a "
                + "single token (s<hash>, g<sha> or a 32-hex MVID), and a value that has to be "
                + "trimmed downstream is a value two readers can disagree about.");
            return 2;
        }

        // ───── THE BUILT-FROM COMMIT — optional, but never written as something it is not ─────
        // 🚨 #4158. Absence is a legitimate state and prints as "(unrecorded)" on every consumer, so
        // this flag is not required the way --framework-mvid is (#3211). What is NOT legitimate is
        // stating a value that reads as absent — a blank one is exactly "unrecorded" wearing a
        // producer's signature, and every consumer would print an empty field instead of the word
        // that says nobody stated it. Refused where it is created, like the blank identity.
        if (sourceCommit is not null && !RevisionShape.IsMatch(sourceCommit))
        {
            Console.Error.WriteLine(
                $"error: --source-commit '{sourceCommit}' is not a revision identifier — it must be "
                + "a single token of letters, digits, '.', '_' or '-' (a git sha, normally the full "
                + "40-character one). The value is printed VERBATIM on every consumer's "
                + "[ModuleLoad] line, so a blank or padded one would render as a field nobody can "
                + "read rather than as the '(unrecorded)' that says nobody stated it. Omit the flag "
                + "to record nothing.");
            return 2;
        }

        // MeshWeaver.Plugins#7184. Optional like the commit, and like it never written as something it is not.
        if (builderInputs is not null && !Sha256Shape.IsMatch(builderInputs))
        {
            Console.Error.WriteLine(
                $"error: --builder-inputs '{builderInputs}' is not a sha256 (64 lowercase hex characters). "
                + "Omit the flag to record nothing.");
            return 2;
        }

        // The closure: entry DLL (+ symbols when present) + the derived private dependency
        // closure when asked for + exactly the files the caller named.
        var closure = new List<string> { moduleName + ".dll" };
        // 🚨 Module-relative NATIVE paths (#4126) — a list of their OWN, never folded into
        // `closure`: that list is FLAT by contract (every consumer of meshweaver/modules filters to
        // entries with no '/' in the remainder), so a `runtimes/<rid>/native/<lib>` entry put there
        // would be silently skipped at the consumer rather than laid out. They also cannot ride
        // `--with`, which refuses any name with a path component.
        var natives = new List<string>();
        var entryPdb = moduleName + ".pdb";
        if (File.Exists(Path.Combine(moduleDirectory, entryPdb)))
            closure.Add(entryPdb);
        // What --deps-closure found declared and could NOT carry (#4367) — judged below, once
        // --with and --with-native are composed, because either may carry it instead.
        IReadOnlyList<DepsClosure.UncarriedAsset> uncarried = [];

        // 🚨 --deps-closure: the module's own package dependencies ride WITH it. Entry-DLL-only
        // bundles landed modules that faulted at first use on their first private dependency
        // (Microsoft.Extensions.AI.OpenAI, Microsoft.Graph — the 2026-08-19/20 memex outage);
        // hand-naming them with --with is whack-a-mole across every module. Derived from the
        // build's own deps.json — see DepsClosure for the platform/own split.
        if (depsClosure)
        {
            var depsPath = Path.Combine(moduleDirectory, moduleName + ".deps.json");
            if (!File.Exists(depsPath))
            {
                Console.Error.WriteLine(
                    $"error: --deps-closure needs {depsPath} — build the module project (the SDK "
                    + "emits it beside the entry DLL)");
                return 2;
            }
            DepsClosure.Result derived;
            try
            {
                derived = DepsClosure.Derive(File.ReadAllText(depsPath), moduleName, ownPlatform);
            }
            catch (Exception e) when (e is InvalidDataException or JsonException)
            {
                Console.Error.WriteLine($"error: --deps-closure could not read {depsPath}: {e.Message}");
                return 2;
            }
            uncarried = derived.Uncarried;
            // An asset for a RID no bundle targets (#4445) is information, never a refusal — one
            // line each, so the pack log still names what was left out.
            foreach (var foreign in derived.NotTargeted)
                Console.WriteLine("deps-closure: " + UncarriedAssetFindings.NotTargetedRid(
                    foreign.Package, foreign.RelativePath, foreign.Rid));
            var present = derived.Files
                .Where(f => File.Exists(Path.Combine(moduleDirectory, f)))
                .ToList();
            var missing = derived.Files.Except(present, StringComparer.OrdinalIgnoreCase).ToList();

            // A derived file ABSENT from a folder that materializes package assets was
            // FRAMEWORK-TRIMMED: the SDK resolved that package to the shared framework
            // (Microsoft.Extensions.* riding in Microsoft.AspNetCore.App), so the consumer's
            // runtime provides it and the bundle need not. Skipped with a line each, never
            // silently. The one case that must STAY an error is a folder that never had package
            // assets at all — a plain classlib build output — where skipping would pack the
            // entry-only bundle this flag exists to abolish. The witness is the PACKAGE UNIVERSE
            // (every non-MeshWeaver package runtime file in the whole graph, platform-reachable
            // ones included): a publish folder contains some of it even when the module's OWN
            // dependencies are entirely framework-trimmed, because the MeshWeaver references drag
            // their package deps in — so an empty intersection cleanly means "wrong folder",
            // never "everything was framework-resolved". (Checking only the module's own derived
            // set got this wrong both ways on CI, 2026-08-20.)
            if (missing.Count > 0
                && !derived.PackageUniverse.Any(f => File.Exists(Path.Combine(moduleDirectory, f))))
            {
                Console.Error.WriteLine(
                    "error: --deps-closure derived files and the folder holds NO package assets at "
                    + "all — pack from `dotnet publish` output (or a CopyLocalLockFileAssemblies "
                    + "build), not a plain build folder. "
                    + $"Missing: {string.Join(", ", missing)}");
                return 2;
            }
            foreach (var file in missing)
                Console.WriteLine($"deps-closure: excluded (framework-resolved): {file}");
            foreach (var file in present)
                if (!closure.Contains(file, StringComparer.OrdinalIgnoreCase))
                    closure.Add(file);
            Console.WriteLine(
                $"deps-closure: bundling {present.Count} private dependency file(s); "
                + $"excluded {derived.ExcludedPlatformCarried.Count} platform-carried, "
                + $"{missing.Count} framework-resolved");

            // 🚨 NATIVE payloads (#4126). Same existence rule as the managed files and for a harder
            // reason: a module that lands without the engine it declared does not degrade, it
            // throws DllNotFoundException at first use. A declared native ABSENT from the folder is
            // reported per file and NOT packed — it is a publish-folder question (a RID-specific
            // asset only materialises for a RID the publish targeted), not a reason to refuse a
            // bundle whose managed closure is complete.
            foreach (var native in derived.Natives)
            {
                var onDisk = Path.Combine(
                    moduleDirectory, native.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(onDisk))
                {
                    Console.WriteLine(
                        $"deps-closure: native declared by '{native.Package}' for {native.Rid} is "
                        + $"not in this publish: {native.RelativePath}");
                    continue;
                }
                // ORDINAL — see DepsClosure: two natives differing only in case are two distinct
                // loadable files on a case-sensitive filesystem, and collapsing them here would
                // lose one after the derivation correctly kept both.
                if (!natives.Contains(native.RelativePath, StringComparer.Ordinal))
                    natives.Add(native.RelativePath);
            }
            if (natives.Count > 0)
                Console.WriteLine(
                    $"deps-closure: bundling {natives.Count} native payload(s): "
                    + string.Join(", ", natives));
        }

        // 🚨 NATIVES DECLARED BY THE CALLER (#4126) — the container lane's half. There is no SDK
        // deps.json on that path to derive from (build-project compiles through Roslyn directly),
        // so the builder derives the payloads from the IMAGE's and the shelf's deps.json, lays
        // them out under the pack input and names them in module-natives.txt; this is where that
        // provenance becomes a bundle section. Enumerating the folder instead would be wrong for
        // the SDK path, where the publish folder legitimately holds natives belonging to
        // PLATFORM-carried packages that the derivation deliberately excludes.
        foreach (var native in extraNatives)
        {
            if (!NuGetPackageWriter.IsModuleNativeLayout(native))
            {
                Console.Error.WriteLine(
                    $"error: --with-native takes a module-relative runtimes/<rid>/native/<file> "
                    + $"path — exactly four segments — got '{native}'. Bytes at any other layout "
                    + "are never probed by the module loader: shipped in appearance, absent in "
                    + "behaviour. A payload that has to live elsewhere is flattened into the "
                    + "module folder and named with --with <file name>, the loader's last probe.");
                return 2;
            }
            var nativePath = Path.Combine(
                moduleDirectory, native.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(nativePath))
            {
                Console.Error.WriteLine(
                    $"error: --with-native file not found: {nativePath} — packing a module that "
                    + "declares an engine it does not carry lands a module that throws "
                    + "DllNotFoundException at its first P/Invoke");
                return 2;
            }
            // ORDINAL: two natives differing only in case are two distinct loadable files on a
            // case-sensitive filesystem (see DepsClosure).
            if (!natives.Contains(native, StringComparer.Ordinal))
                natives.Add(native);
        }
        if (extraNatives.Count > 0)
            Console.WriteLine(
                $"with-native: bundling {extraNatives.Count} declared native payload(s): "
                + string.Join(", ", extraNatives));

        foreach (var extra in extras)
        {
            if (Path.GetFileName(extra) != extra)
            {
                Console.Error.WriteLine(
                    $"error: --with takes a plain file name inside the module folder, got '{extra}'");
                return 2;
            }
            if (!File.Exists(Path.Combine(moduleDirectory, extra)))
            {
                Console.Error.WriteLine(
                    $"error: --with file not found: {Path.Combine(moduleDirectory, extra)} — "
                    + "packing a partial closure would land a module that faults at first use");
                return 2;
            }
            if (!closure.Contains(extra, StringComparer.OrdinalIgnoreCase))
                closure.Add(extra);
        }

        // ───────── THE PLATFORM-SHIPPED WITNESS — measured, never a list (#3732) ─────────
        // 🚨 Everything above composes the closure from DECLARATIONS: --with names what the lane's
        // classification said may ride, --deps-closure walks a graph whose platform/module split
        // comes from --own-platform, and BOTH ultimately rest on a node repo's hand-maintained
        // src/platform-shipped.txt. A declaration goes stale silently, in both directions, the
        // moment a project moves in or out of the image — and it did: measured on
        // MeshWeaver.Plugins main 2026-09-08, 14 of 37 module bundles carry 27 copies of
        // MeshWeaver.AI / MeshWeaver.Markdown.Collaboration, both of which the portal image SEEDS
        // under /app/modules/<Name>/ (Plugins#1515). MeshWeaver.* binds by a strictly synchronised
        // AssemblyVersion, so two copies under one simple name are ONE identity: the loader keeps
        // whichever it saw first, every NodeType whose dependency record named the other build is
        // DECLINED at adoption, and the loser reads on the health check as "landed but not yet
        // loaded" — which on memex.systemorph.com meant MeshWeaver.Blazor.Views never activated and
        // every skinned StackControl rendered through FallbackHtml.
        //
        // So the bytes get a SECOND, INDEPENDENT reading — a typed measurement of the host they
        // were compiled against, taken over the actual file list at the moment it is written. On a
        // lane whose classification is also measured the two agree and this drops NOTHING, which is
        // what makes the count a control: a non-zero drop line means the two readings disagree and
        // is worth reading. A caller driving module-pack directly gets the protection without
        // knowing the classification exists.
        // Not a refusal, deliberately: shipping a correct bundle with a loud line beats reddening a
        // delivery lane over a disagreement whose resolution is already in hand. Every drop is
        // printed with the evidence it rests on, so the log says which witness answered.
        if (platformApp is not null)
        {
            var (platformShipped, witnessProblem) = PlatformShippedAssemblies.Read(platformApp);
            if (platformShipped is null)
            {
                Console.Error.WriteLine(
                    $"error: --platform-app '{platformApp}' cannot answer what the platform ships — "
                    + witnessProblem
                    + ". A witness that reads nothing strips nothing while logging exactly like a "
                    + "clean measurement, so the pack stops instead.");
                return 2;
            }
            var dropped = new List<string>();
            foreach (var file in closure.ToList())
            {
                var simple = Path.GetFileNameWithoutExtension(file);
                // The ENTRY is never judged here. A module the image seeds under modules/<Name>/ is
                // MEANT to be superseded by a landed bundle of itself (ModuleActivation's
                // usable-persisted-entry override), and a module the image carries in its app
                // closure is the two-producer FATAL that BakeHost.ShippedByHostProblem refuses at
                // the bake, where both provenances are in one hand. This step is about the copies
                // that RIDE, which no gate looked at at all.
                if (string.Equals(simple, moduleName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!PlatformShippedAssemblies.IsPlatformAssemblyName(simple))
                    continue;
                if (!platformShipped.TryGetValue(simple, out var evidence))
                    continue;
                closure.Remove(file);
                dropped.Add(file);
                Console.WriteLine(
                    $"platform-shipped: dropped {file} — the platform host ships {simple} "
                    + $"({Describe(evidence.How)}: {evidence.Evidence}); a second copy beside the "
                    + "module is one assembly identity with two builds");
            }
            Console.WriteLine(
                $"platform-shipped: measured against {Path.GetFullPath(platformApp)} — "
                + $"{platformShipped.Count} MeshWeaver.* assembl(y|ies) shipped by that host, "
                + $"{dropped.Count} dropped from this bundle's closure");
        }

        // ───────── WHAT THE DERIVATION COULD NOT CARRY — refused unless something NAMED carries it ─────────
        // 🚨 #4367 (the last stage of #4126). These two shapes used to print as `warning:` and pack
        // anyway, leaving the module on the host-supplies-it fallback: a RID-specific MANAGED
        // assembly (the flat closure has one slot per name and no way to choose a RID) and a
        // native at a layout the loader never probes. Armed on a MEASUREMENT, the #3240 shape: the
        // full wave of both publishing repos (MeshWeaver.Plugins run 34939850754, 41 bundles, 3 on
        // this --deps-closure path; MeshWeaver.SocialMedia run 34941532528, 1 bundle, on it)
        // printed ZERO of either warning, so the refusal has no live victim.
        //
        // 🚨 THE REFUSAL MUST BE SATISFIABLE BY THE STEP ITS OWN MESSAGE PRESCRIBES. deps.json
        // keeps declaring the asset after the author follows the advice, so refusing on the
        // derivation's findings alone would refuse the fix too and block a legitimate module
        // forever. So each finding is refused only when NOTHING the caller named carries it:
        //   * `--with <its file name>` — the file the author flattened into the module folder, in
        //     the bundle as written (the witness above may have dropped a --with file). Named, not
        //     merely present: a RID-agnostic copy that rides by derivation is exactly the silent
        //     "which RID's copy" choice the refusal exists to stop, so it does not count;
        //   * for a native, the payload at `runtimes/<its rid>/native/<its file name>` — carried
        //     by --with-native or by the derivation itself. That is the exact slot the loader
        //     probes for that RID and that name, so it is carried whoever put it there.
        // The ordinal/ignore-case split is the same one the rest of this file draws: a native's
        // identity is its file name on a case-sensitive filesystem, an assembly's is not.
        var refused = new List<DepsClosure.UncarriedAsset>();
        foreach (var asset in uncarried)
        {
            if (CarrierOf(asset, extras, closure, natives) is { } carrier)
                Console.WriteLine(
                    $"deps-closure: '{asset.Package}' declares {asset.RelativePath}, which the "
                    + $"derivation does not carry — carried by {carrier}");
            else
                refused.Add(asset);
        }
        if (refused.Count > 0)
        {
            foreach (var asset in refused)
                Console.Error.WriteLine($"error: {asset.Describe()}");
            Console.Error.WriteLine(
                $"error: --deps-closure refuses the pack: {refused.Count} declared asset(s) the "
                + "bundle would not carry, and nothing named with --with / --with-native carries "
                + "them. A module that lands without an asset its own dependency graph declares "
                + "faults at first use wherever the host does not happen to supply it (#4367).");
            return 2;
        }

        var manifest = new PluginManifest(
            plugin, PluginManifest.IdPrefix + plugin, packageVersion, plugin, null, []);

        // The package tree, walked in a stable order so two packs of the same tree produce
        // byte-identical manifests. obj/bin are a developer's build residue, never package content
        // — the exclusions the retired node-package packer applied (PluginPacker, removed 2026-08-30).
        // 🚨 STATIC WEB ASSETS ride the bundle. A view pack's CSS/JS reaches the browser through
        // the host's build-time static-web-assets graph — i.e. through the ProjectReference the
        // module lane removes — so without this a landed view pack renders unstyled and its
        // collocated JS 404s. A standalone RCL publish lays them under wwwroot/ (its own assets at
        // the root, dependencies' already namespaced under wwwroot/_content/<Dep>/), which is the
        // exact shape MeshModuleStaticAssetExtensions serves from modules/<Name>/wwwroot.
        //
        // 🚨 THE PRECONDITION THIS WALK RESTS ON, stated because it was silently false for three
        // weeks (#2384): EVERY asset kind must already be UNDER <out>/wwwroot at the relative path
        // it will be served at. A directory walk cannot see an asset a producer only DECLARES, and
        // two of the SDK's three kinds — the collocated `Foo.razor.js` and the `.styles.css`
        // aggregate — exist nowhere in the project's own wwwroot/ tree. `dotnet publish` does
        // materialise both there (measured against SDK 10.0.400, 2026-09-15:
        // `Components/Badge.razor.js` lands at `publish/wwwroot/Components/Badge.razor.js`), so the
        // SDK lane has always been complete; the CONTAINER lane's builder has to reproduce them,
        // and `ProjectBuild.EmitStaticAssets` is where that obligation lives. Reading a
        // static-web-assets manifest here instead would not help: the in-image builder writes none,
        // and the lane that does write one already satisfies this walk.
        // `check-bundle-static-assets.py` asserts the outcome per file, for both lanes.
        var assetRoot = Path.Combine(moduleDirectory, "wwwroot");
        var staticAssets = Directory.Exists(assetRoot)
            ? Directory.EnumerateFiles(assetRoot, "*", SearchOption.AllDirectories)
                .Select(f => "wwwroot/" + Path.GetRelativePath(assetRoot, f)
                    .Replace(Path.DirectorySeparatorChar, '/'))
                .OrderBy(r => r, StringComparer.Ordinal)
                .ToList()
            : [];

        var contentFiles = new List<string>();
        var includeSource = false;
        if (contentDirectory is not null)
        {
            if (!Directory.Exists(contentDirectory))
            {
                Console.Error.WriteLine($"error: content directory not found: {contentDirectory}");
                return 2;
            }
            // 🚨 THE PACKAGE DECIDES, and the default is NOT to ship source. Source is the one
            // part of a package that a consumer does not need in order to USE it — the compiled
            // assemblies are right here in the same bundle — and shipping it is therefore a
            // deliberate act, not a side effect of publishing. Defaulting the other way would have
            // every package's C# leave the building the first time anyone packed it with a tree.
            includeSource = includeSourceOverride ?? ReadIncludeSourceFromRoot(contentDirectory);

            contentFiles.AddRange(Directory
                .EnumerateFiles(contentDirectory, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(contentDirectory, f)
                    .Replace(Path.DirectorySeparatorChar, '/'))
                .Where(r => !r.StartsWith("obj/", StringComparison.Ordinal)
                            && !r.StartsWith("bin/", StringComparison.Ordinal)
                            && !r.StartsWith(".worktrees/", StringComparison.Ordinal))
                // A .cs file IS a Code node in this repo's node-per-file layout, so withholding
                // source and withholding those nodes are the same operation.
                .Where(r => includeSource || !r.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                .OrderBy(r => r, StringComparer.Ordinal));

            if (contentFiles.Count == 0)
            {
                // Silence here would ship a bundle that LOOKS complete and cannot be consumed.
                Console.Error.WriteLine(
                    $"error: --content {contentDirectory} contains no files to ship"
                    + (includeSource ? "" : " (source is excluded — set content.includeSource"
                                             + " on the package root, or pass --include-source)"));
                return 2;
            }
        }

        var manifestJson = JsonSerializer.Serialize(
            new
            {
                plugin,
                version = packageVersion,
                // The exact platform build behind these bytes — never null by the time we get here
                // (#3211 refuses above). The consumer's LANDING gate is still the module section's
                // minMeshVersion floor below; this is what its UPDATE decision compares (#3154).
                frameworkMvid,
                // #4158 — what the bytes were built FROM, beside what they were built AGAINST.
                // Omitted entirely when unstated (WhenWritingNull below), so a consumer reading an
                // absent field and a consumer reading an older bundle answer the same thing.
                sourceCommit,
                // MeshWeaver.Plugins#7184 — what the bytes were built WITH. Omitted when unstated.
                builderInputs,
                module = new { assemblyName = moduleName, assemblies = closure, minMeshVersion,
                    staticAssets = staticAssets.Count > 0 ? staticAssets : null,
                    // #4126 — DECLARED, like every other section, so BundleReader never enumerates
                    // a folder. Omitted entirely when there are none (WhenWritingNull below), so a
                    // bundle from before this existed and one that simply has no native read the
                    // same.
                    nativeAssets = natives.Count > 0 ? natives : null,
                },
                // DECLARED, so BundleReader.ReadContent stays manifest-driven — these files are
                // written into a consumer's working tree, and a glob would recreate anything a
                // future producer happens to drop in the folder.
                content = contentFiles.Count > 0 ? contentFiles : null,
                // DECLARED, never inferred from the file list: a consumer that cannot resolve a
                // shared=@ include must be able to tell "withheld" (its build cannot succeed) from
                // "this package has no C#" (nothing is wrong).
                sourceIncluded = contentFiles.Count > 0 ? includeSource : (bool?)null,
            },
            new JsonSerializerOptions
            {
                WriteIndented = true,
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            });

        var entries = closure
            .Select(fileName =>
            {
                var path = Path.Combine(moduleDirectory, fileName);
                return new NuGetPackageWriter.Entry(
                    NuGetPackageWriter.ModuleEntryPathFor(fileName), () => File.OpenRead(path));
            })
            .ToList();

        entries.AddRange(staticAssets.Select(relative =>
        {
            var path = Path.Combine(moduleDirectory, relative.Replace('/', Path.DirectorySeparatorChar));
            return new NuGetPackageWriter.Entry(
                NuGetPackageWriter.ModuleAssetEntryPathFor(relative), () => File.OpenRead(path));
        }));

        entries.AddRange(natives.Select(relative =>
        {
            var path = Path.Combine(moduleDirectory, relative.Replace('/', Path.DirectorySeparatorChar));
            return new NuGetPackageWriter.Entry(
                NuGetPackageWriter.ModuleNativeEntryPathFor(relative), () => File.OpenRead(path));
        }));

        entries.AddRange(contentFiles.Select(relative =>
        {
            var path = Path.Combine(contentDirectory!, relative.Replace('/', Path.DirectorySeparatorChar));
            return new NuGetPackageWriter.Entry(
                $"{NuGetPackageWriter.ContentFolder}/{relative}", () => File.OpenRead(path));
        }));

        Directory.CreateDirectory(outputDirectory);
        var bundlePath = Path.Combine(
            outputDirectory, $"{manifest.PackageId}.{packageVersion}.module.nupkg");
        if (File.Exists(bundlePath))
            File.Delete(bundlePath);
        using (var output = File.Create(bundlePath))
            NuGetPackageWriter.Write(output, manifest, packageVersion, entries, manifestJson);

        Console.WriteLine(
            $"packed {Path.GetFileName(bundlePath)} — module {moduleName}, "
            + $"{closure.Count} file(s), {contentFiles.Count} node file(s) "
            + $"({(includeSource ? "with" : "WITHOUT")} source), "
            + $"floor {minMeshVersion ?? "(none)"}, "
            // "framework", not "MVID": an MVID is only ONE of the three shapes FrameworkBuildIdentity
            // resolves — a manifest-bearing host answers a surface identity `s<hash>`, a CI build
            // answers its stamped commit identity `g<sha>`, and the anchor's raw MVID is the last
            // fallback. A CI-packed bundle therefore almost never carries an MVID, and a log line
            // calling it one sends the next reader looking for the wrong string.
            + $"built against framework {frameworkMvid}");
        return 0;
    }
}
