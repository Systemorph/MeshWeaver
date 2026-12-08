using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using MeshWeaver.ComboVerifier;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Plugin.Packaging;
using Xunit;

namespace MeshWeaver.PluginTester.Test;

/// <summary>
/// Pins the combo gate's REUSE of the producing repositories' sealed NodeType bundles
/// (MeshWeaver#4413, owner decision option C, step 1).
///
/// <para><b>The defect.</b> Every slot of every combo run compiled the instance's whole tree from
/// source before gating it — 218 NodeTypes, 9.0 of the 25-minute budget on memex (run
/// 43319782317, job 131538029960: <c>compiled 218 NodeType(s)</c>, 22:34:31 → 22:43:34) — although
/// each of those types is already baked and SEALED for the same framework identity by its producing
/// repository's own lane. The build architecture's rule is content-addressed outputs: an unchanged
/// input is never recompiled.</para>
///
/// <para>The docker CLI is replaced by <see cref="DockerImageGate.DockerOverride"/>. The regression
/// guard (<see cref="ATreeEveryoneSealed_RunsNoBake_AndSeedsTheSealedBundles"/>) fails on the code
/// before this change, which always ran a <c>compile</c> over the whole work root.</para>
/// </summary>
public sealed class ComboGateReusesSealedBundlesTest : IDisposable
{
    private const string Image = "meshweaver.azurecr.io/memex-portal-ai:3.1.13074";
    private const string Identity = "c003e001";
    private static readonly TimeSpan Budget = TimeSpan.FromMinutes(25);

    private readonly string scratch = Directory.CreateTempSubdirectory("combo-reuse-").FullName;
    private readonly IoPoolRegistry pools = new();

    private string WorkRoot => Path.Combine(scratch, "slot-2");
    private string SealDir => Path.Combine(scratch, "sealed", "plugins");
    private string HostDir => Path.Combine(scratch, "host");

    /// <summary>A combo of three packages: <c>Lib</c>, <c>App</c> (whose NodeType includes Lib's
    /// sources) and <c>Other</c> (independent).</summary>
    public ComboGateReusesSealedBundlesTest()
    {
        Directory.CreateDirectory(SealDir);
        Directory.CreateDirectory(HostDir);
        WritePackage("Lib", "lib v1");
        WritePackage("App", "app v1", sources: "shared=@Lib/Shared/Source");
        WritePackage("Other", "other v1");
    }

    /// <summary>Releases the pools and deletes the case's scratch tree.</summary>
    public void Dispose()
    {
        pools.Dispose();
        Directory.Delete(scratch, recursive: true);
    }

    /// <summary>A package whose sealed bundle is byte-for-byte this tree's build is reused.</summary>
    [Fact]
    public void ASealedBundleOfTheSameTree_IsReused()
    {
        SealAll();
        var plan = Plan();

        Assert.Equal(["App", "Lib", "Other"], plan.Reused.Keys);
        Assert.Empty(plan.Rebuilt);
        Assert.True(plan.BakesNothing);
    }

    /// <summary>🚨 The instance runs an OLDER tree than the one sealed: its bytes are not the seal's,
    /// so that package is rebuilt — and so is every package whose assembly includes its sources,
    /// while an independent package keeps its seal.</summary>
    [Fact]
    public void ATreeThatDiffersFromItsSeal_IsRebuilt_WithEveryPackageIncludingItsSources()
    {
        SealAll();
        WritePackage("Lib", "lib v0 — the instance has not taken v1 yet");
        var plan = Plan();

        Assert.Equal(["Other"], plan.Reused.Keys);
        Assert.Contains("differs", plan.Rebuilt["Lib"]);
        Assert.Contains("includes sources of 'Lib'", plan.Rebuilt["App"]);
        Assert.Equal(["App", "Lib"], plan.Staged);
    }

    /// <summary>A rebuilt package's install dependencies are staged with it, so its bake resolves —
    /// even when they themselves keep their seal.</summary>
    [Fact]
    public void ARebuiltPackage_StagesWhatItNeeds()
    {
        SealAll();
        WritePackage("App", "app v2", sources: "shared=@Lib/Shared/Source");
        var plan = Plan();

        Assert.Equal(["Lib", "Other"], plan.Reused.Keys);
        Assert.Equal(["App"], plan.Rebuilt.Keys);
        Assert.Equal(["App", "Lib"], plan.Staged);
    }

    /// <summary>A bundle keyed to another framework identity is never reused, and neither is a
    /// package no seal carries.</summary>
    [Fact]
    public void AnotherIdentity_OrNoSeal_IsRebuilt()
    {
        Seal("Lib", identity: "c003e002");
        Seal("App");
        var plan = Plan();

        Assert.Contains("c003e002", plan.Rebuilt["Lib"]);
        Assert.Contains("no fetched seal", plan.Rebuilt["Other"]);
        Assert.Contains("includes sources of 'Lib'", plan.Rebuilt["App"]);
        Assert.Empty(plan.Reused);
    }

    /// <summary>🚨 A package that declares NO NodeType has nothing to compile, so no producer ever
    /// seals a bundle for it. It is neither rebuilt nor a root of the bake — and above all its install
    /// closure is not dragged into the bake. The first combo run after the reuse landed (43586622051,
    /// slot 2) counted every such package as "no fetched seal carries a bundle for it" and staged it
    /// with its dependencies: 35 of 81 packages reused, 155 NodeTypes still compiled. Fails on that
    /// code: <c>Docs</c> lands in <c>Rebuilt</c> and <c>Lib</c>, whose seal stands, is staged.</summary>
    [Fact]
    public void APackageWithNoNodeType_IsNotRebuilt_AndStagesNothing()
    {
        SealAll();
        WriteTypelessPackage("Docs", nodeTypedBy: "Lib/Thing");
        var plan = Plan();

        Assert.Equal(["App", "Lib", "Other"], plan.Reused.Keys);
        Assert.Empty(plan.Rebuilt);
        Assert.Equal(["Docs"], plan.NoNodeTypes);
        Assert.True(plan.BakesNothing);
    }

    /// <summary>A package with no NodeType can still hold SOURCES another package's NodeType includes.
    /// No seal carries those bytes, so the includer cannot be shown to be its seal's build and is
    /// rebuilt — conservative, as for a rebuilt source package — and the source package is staged
    /// with it, because the includer's bake needs it installed.</summary>
    [Fact]
    public void APackageIncludingSourcesOfAPackageWithNoNodeType_IsRebuilt()
    {
        WriteTypelessPackage("Snippets");
        WritePackage("App", "app v1", sources: "shared=@Snippets/Shared/Source");
        SealAll();
        var plan = Plan();

        Assert.Equal(["Lib", "Other"], plan.Reused.Keys);
        Assert.Contains("includes sources of 'Snippets', which declares no NodeType", plan.Rebuilt["App"]);
        Assert.Equal(["App", "Snippets"], plan.Staged);
    }

    /// <summary>An unreadable seal file reuses nothing, and is NAMED rather than skipped.</summary>
    [Fact]
    public void AnUnreadableSeal_IsNamed()
    {
        SealAll();
        File.WriteAllText(Path.Combine(SealDir, "Broken.zip"), "not a zip");
        var plan = Plan();

        Assert.Contains(plan.SealProblems, p => p.Contains("Broken.zip", StringComparison.Ordinal));
        Assert.Equal(3, plan.Reused.Count);
    }

    /// <summary>🚨 THE REGRESSION GUARD: when every package's sealed bundle is this tree's build,
    /// no compile runs, and the gate consumes the sealed bundles as its seed.</summary>
    [Fact]
    public void ATreeEveryoneSealed_RunsNoBake_AndSeedsTheSealedBundles()
    {
        SealAll();
        var docker = new FakeDocker();
        var run = Gate(docker).Execute(Image, WorkRoot, CancellationToken.None);

        Assert.Null(run.Error);
        var container = Assert.Single(docker.Containers);
        Assert.DoesNotContain("compile", container);
        Assert.Equal("--seed", container[^2]);

        var seed = DockerImageGate.BakeRootFor(WorkRoot);
        Assert.Equal(Identity, File.ReadAllText(Path.Combine(seed, DockerImageGate.FrameworkMvidFile)));
        Assert.Equal(
            ["App", "Lib", "Other"],
            Directory.EnumerateFiles(seed, "*.zip").Select(f => BundleReader.ReadManifest(f)?.Plugin)
                .OrderBy(p => p, StringComparer.Ordinal));
    }

    /// <summary>When a package is rebuilt, the bake mounts ONLY the staged packages — never the
    /// whole work root — and the seed is that bake plus the reused bundles it did not produce.</summary>
    [Fact]
    public void ARebuiltPackage_IsBakedAlone_AndTheSeedCombinesBothHalves()
    {
        SealAll();
        WritePackage("Other", "other v2");
        var docker = new FakeDocker(onCompile: (work, bake) =>
        {
            Assert.Equal(["Other"], Directory.EnumerateDirectories(work).Select(Path.GetFileName));
            File.WriteAllText(Path.Combine(bake, DockerImageGate.FrameworkMvidFile), Identity);
            WriteBundle(Path.Combine(bake, "Other.zip"), "Other", Identity, "other v2");
        });
        var run = Gate(docker).Execute(Image, WorkRoot, CancellationToken.None);

        Assert.Null(run.Error);
        Assert.Equal(2, docker.Containers.Count);
        Assert.Contains($"{SealedBundleReuse.StageRootFor(WorkRoot)}:/work", docker.Containers[0]);
        // This host's tester declares no capability (there is none in it): an older gate host is
        // never handed an argument it would refuse (MeshWeaver#8504).
        Assert.DoesNotContain("--prebuilt", docker.Containers[0]);
        var seed = DockerImageGate.BakeRootFor(WorkRoot);
        Assert.Equal(
            ["App", "Lib", "Other"],
            Directory.EnumerateFiles(seed, "*.zip").Select(f => BundleReader.ReadManifest(f)?.Plugin)
                .OrderBy(p => p, StringComparer.Ordinal));
    }

    /// <summary>🚨 MeshWeaver#8504: when the gate host's tester declares
    /// <see cref="TesterCapabilities.CompilePrebuilt"/>, the bake is handed every fetched seal
    /// directory, read-only, so it adopts each staged NodeType whose sealed assembly matches this tree
    /// instead of compiling it.</summary>
    [Fact]
    public void ATesterThatDeclaresIt_IsHandedTheSealsForPerTypeAdoption()
    {
        // The real tester assembly, which declares the capability in its metadata.
        File.Copy(Path.Combine(AppContext.BaseDirectory, "mw-plugin-test.dll"), Path.Combine(HostDir, "mw-plugin-test.dll"));
        SealAll();
        WritePackage("Other", "other v2");
        var docker = new FakeDocker(onCompile: (_, bake) =>
        {
            File.WriteAllText(Path.Combine(bake, DockerImageGate.FrameworkMvidFile), Identity);
            WriteBundle(Path.Combine(bake, "Other.zip"), "Other", Identity, "other v2");
        });
        var run = Gate(docker).Execute(Image, WorkRoot, CancellationToken.None);

        Assert.Null(run.Error);
        var compile = docker.Containers[0];
        Assert.Contains($"{Path.GetFullPath(SealDir)}:{DockerImageGate.PrebuiltMount}/0:ro", compile);
        var at = compile.IndexOf("--prebuilt");
        Assert.True(at > 0, "the compile call carries no --prebuilt");
        Assert.Equal($"{DockerImageGate.PrebuiltMount}/0", compile[at + 1]);
        // The gate call is unchanged: it consumes the bake, it never reads the seals itself.
        Assert.DoesNotContain("--prebuilt", docker.Containers[1]);
    }

    /// <summary>🚨 MeshWeaver#8504: a type its producer has not sealed yet compiled from scratch on
    /// every run (77 types, three runs in a row, each killed at the budget). When the caller hands a
    /// cache directory and the gate host's tester accepts <c>--compile-cache</c>, the BAKE gets it,
    /// writable, so the next run reuses those compiles; the gate call never sees it.</summary>
    [Fact]
    public void ATesterThatAcceptsIt_IsHandedTheCompileCache_TheGateIsNot()
    {
        File.Copy(Path.Combine(AppContext.BaseDirectory, "mw-plugin-test.dll"), Path.Combine(HostDir, "mw-plugin-test.dll"));
        SealAll();
        WritePackage("Other", "other v2");
        var cache = Path.Combine(scratch, "compile-cache");
        var docker = new FakeDocker(onCompile: (_, bake) =>
        {
            File.WriteAllText(Path.Combine(bake, DockerImageGate.FrameworkMvidFile), Identity);
            WriteBundle(Path.Combine(bake, "Other.zip"), "Other", Identity, "other v2");
        });
        var log = new StringWriter();
        var run = Gate(docker, cache, log).Execute(Image, WorkRoot, CancellationToken.None);

        Assert.Null(run.Error);
        Assert.True(Directory.Exists(cache), "the cache directory is created for the bake to write");
        var compile = docker.Containers[0];
        Assert.Contains($"{Path.GetFullPath(cache)}:{DockerImageGate.CompileCacheMountPath}", compile);
        var at = compile.IndexOf("--compile-cache");
        Assert.True(at > compile.IndexOf("compile"), "--compile-cache is a tester argument, after the image");
        Assert.Equal(DockerImageGate.CompileCacheMountPath, compile[at + 1]);
        Assert.DoesNotContain("--compile-cache", docker.Containers[1]);
        Assert.DoesNotContain($"{Path.GetFullPath(cache)}:{DockerImageGate.CompileCacheMountPath}", docker.Containers[1]);
        Assert.Contains("compile cache: ON", log.ToString());
    }

    /// <summary>🚨 The bake runs as the portal image's non-root user: the cache root and everything
    /// restored under it must be writable by others, or the tester refuses the cache
    /// (UnauthorizedAccessException on '/compile-cache/entries', run 48125819933) and stores nothing.</summary>
    [Fact]
    public void TheCompileCache_IsMadeWritableForTheContainersUser_RestoredEntriesIncluded()
    {
        if (OperatingSystem.IsWindows())
            return;
        File.Copy(Path.Combine(AppContext.BaseDirectory, "mw-plugin-test.dll"), Path.Combine(HostDir, "mw-plugin-test.dll"));
        var cache = Path.Combine(scratch, "restored-cache");
        var entries = Directory.CreateDirectory(Path.Combine(cache, "entries", "ab"));
        var file = Path.Combine(entries.FullName, "entry.json");
        File.WriteAllText(file, "{}");
        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        File.SetUnixFileMode(cache, ownerOnly);
        File.SetUnixFileMode(entries.FullName, ownerOnly);
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        Assert.Equal(Path.GetFullPath(cache), DockerImageGate.CompileCacheMount(cache, HostDir));

        foreach (var directory in new[] { cache, Path.Combine(cache, "entries"), entries.FullName })
            Assert.True(File.GetUnixFileMode(directory).HasFlag(UnixFileMode.OtherWrite | UnixFileMode.OtherExecute),
                $"'{directory}' is not writable by the container's user");
        Assert.True(File.GetUnixFileMode(file).HasFlag(UnixFileMode.OtherWrite), "a restored entry is not writable by the container's user");
    }

    /// <summary>A gate host whose tester declares nothing may predate <c>--compile-cache</c>: it is
    /// never handed the option (an unknown argument would kill the bake and land a NotVerifiable),
    /// and the log says why the cache is off.</summary>
    [Fact]
    public void ATesterThatDeclaresNothing_IsNotHandedTheCompileCache()
    {
        SealAll();
        WritePackage("Other", "other v2");
        var docker = new FakeDocker(onCompile: (_, bake) =>
        {
            File.WriteAllText(Path.Combine(bake, DockerImageGate.FrameworkMvidFile), Identity);
            WriteBundle(Path.Combine(bake, "Other.zip"), "Other", Identity, "other v2");
        });
        var log = new StringWriter();
        var run = Gate(docker, Path.Combine(scratch, "compile-cache"), log).Execute(Image, WorkRoot, CancellationToken.None);

        Assert.Null(run.Error);
        Assert.DoesNotContain("--compile-cache", docker.Containers[0]);
        Assert.Contains($"compile cache: OFF — the gate host's tester does not declare '{TesterCapabilities.CompileCache}'", log.ToString());
    }

    /// <summary>The acceptance rule: the explicit capability, or <c>compile-prebuilt</c> (younger than
    /// the cache option, so a tester declaring it has both); a tester declaring neither does not.</summary>
    [Fact]
    public void CompileCacheAcceptance_FollowsTheDeclaredCapabilities()
    {
        Assert.True(TesterCapabilities.AcceptsCompileCache([TesterCapabilities.CompileCache]));
        Assert.True(TesterCapabilities.AcceptsCompileCache([TesterCapabilities.CompilePrebuilt]));
        Assert.False(TesterCapabilities.AcceptsCompileCache([]));
        Assert.False(TesterCapabilities.AcceptsCompileCache(["something-else"]));
    }

    /// <summary>A bake keyed to another identity than the reused bundles cannot be one seed.</summary>
    [Fact]
    public void ABakeOfAnotherIdentity_IsAnError()
    {
        SealAll();
        WritePackage("Other", "other v2");
        var docker = new FakeDocker(onCompile: (_, bake) =>
        {
            File.WriteAllText(Path.Combine(bake, DockerImageGate.FrameworkMvidFile), "c003e009");
            WriteBundle(Path.Combine(bake, "Other.zip"), "Other", "c003e009", "other v2");
        });
        var run = Gate(docker).Execute(Image, WorkRoot, CancellationToken.None);

        Assert.Contains("c003e009", run.Error);
        Assert.Single(docker.Containers);
    }

    // ── helpers ─────────────────────────────────────────────────────────────────────────────

    private SealedBundleSource Source => new([SealDir], Identity);

    private SealedBundlePlan Plan() => SealedBundleReuse.Plan(WorkRoot, Source);

    private DockerImageGate Gate(FakeDocker docker, string? compileCache = null, TextWriter? log = null) =>
        new(pools, Budget, log ?? TextWriter.Null, DockerImageGate.FleetPlatform, HostDir,
            modules: null, sealedBundles: Source, compileCache: compileCache)
        {
            DockerOverride = docker.Call,
        };

    private void WritePackage(string id, string text, string? sources = null)
    {
        var root = Path.Combine(WorkRoot, id);
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
        Directory.CreateDirectory(Path.Combine(root, "Shared", "Source"));
        foreach (var (path, content) in PackageFiles(id, text, sources))
            File.WriteAllText(Path.Combine(root, path), content);
    }

    /// <summary>A package with an index, a guide page and shared sources — but no NodeType. With
    /// <paramref name="nodeTypedBy"/> its guide is typed by a path into another package, which is an
    /// INSTALL edge to that package and no compile input.</summary>
    private void WriteTypelessPackage(string id, string? nodeTypedBy = null)
    {
        var root = Path.Combine(WorkRoot, id);
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
        Directory.CreateDirectory(Path.Combine(root, "Shared", "Source"));
        File.WriteAllText(Path.Combine(root, "index.json"),
            $$"""{"id":"{{id}}","name":"{{id}}","nodeType":"Markdown"}""");
        File.WriteAllText(Path.Combine(root, "Guide.json"),
            $$"""{"id":"Guide","nodeType":"{{nodeTypedBy ?? "Markdown"}}","content":"a guide"}""");
        File.WriteAllText(Path.Combine(root, "Shared", "Source", "Code.cs"), $"// {id}");
    }

    private static IEnumerable<(string Path, string Content)> PackageFiles(
        string id, string text, string? sources)
    {
        yield return ("index.json", $$"""{"id":"{{id}}","name":"{{id}}","nodeType":"Markdown"}""");
        yield return (Path.Combine("Shared", "Source", "Code.cs"), $"// {text}");
        var sourceList = sources is null ? "" : $$""","sources":["{{sources}}"]""";
        yield return ("Thing.json",
            "{\"id\":\"Thing\",\"nodeType\":\"NodeType\",\"content\":{\"$type\":\"NodeTypeDefinition\""
            + sourceList + "}}");
    }

    private void SealAll()
    {
        Seal("Lib");
        Seal("App");
        Seal("Other");
    }

    /// <summary>Seals <paramref name="id"/>'s CURRENT tree — what its producing lane baked.</summary>
    private void Seal(string id, string identity = Identity)
    {
        var root = Path.Combine(WorkRoot, id);
        var content = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(f => (Relative: Path.GetRelativePath(root, f).Replace('\\', '/'), Bytes: File.ReadAllBytes(f)))
            .OrderBy(f => f.Relative, StringComparer.Ordinal)
            .ToList();
        using var file = File.Create(Path.Combine(SealDir, id + ".zip"));
        BundleWriter.Write(file, id, "1.0.0", identity,
            [new BundleWriter.AssemblyEntry($"{id}/Thing", () => new MemoryStream([1, 2, 3]))],
            "4b97be19",
            [.. content.Select(c => new BundleWriter.ContentEntry(c.Relative, () => new MemoryStream(c.Bytes)))],
            sourceIncluded: true, producerPlatformVersion: "3.1.13074");
    }

    private static void WriteBundle(string path, string id, string identity, string text)
    {
        using var file = File.Create(path);
        BundleWriter.Write(file, id, "1.0.0", identity,
            [new BundleWriter.AssemblyEntry($"{id}/Thing", () => new MemoryStream([4, 5, 6]))],
            "4b97be19",
            [new BundleWriter.ContentEntry("index.json", () => new MemoryStream(Encoding.UTF8.GetBytes(text)))],
            sourceIncluded: true, producerPlatformVersion: "3.1.13074");
    }

    /// <summary>Answers the inspect calls as present for the fleet platform and records every
    /// <c>docker run</c>; a <c>compile</c> container runs <paramref name="onCompile"/> against the
    /// host side of its <c>/work</c> and <c>/bake</c> mounts.</summary>
    private sealed class FakeDocker(Action<string, string>? onCompile = null)
    {
        public List<ImmutableArray<string>> Containers { get; } = [];

        public DockerImageGate.DockerResult Call(
            IReadOnlyList<string> args, CancellationToken ct, TimeSpan budget)
        {
            if (args[0] == "image")
                return new DockerImageGate.DockerResult(0,
                    args.Contains("{{.Os}}/{{.Architecture}}") ? DockerImageGate.FleetPlatform
                    : args.Contains("{{json .Config.Env}}") ? "[\"PATH=/usr/bin\"]" : "sha256:x",
                    TimedOut: false);
            Containers.Add([.. args]);
            if (!args.Contains("compile"))
                return new DockerImageGate.DockerResult(0, "gate ran", TimedOut: false);
            var mounts = Enumerable.Range(0, args.Count - 1).Where(i => args[i] == "-v")
                .Select(i => args[i + 1]).ToList();
            var work = mounts.Single(m => m.EndsWith(":/work", StringComparison.Ordinal))[..^":/work".Length];
            var bake = mounts.Single(m => m.EndsWith(":/bake", StringComparison.Ordinal))[..^":/bake".Length];
            (onCompile ?? throw new InvalidOperationException("no compile expected"))(work, bake);
            return new DockerImageGate.DockerResult(0, "baked", TimedOut: false);
        }
    }
}
