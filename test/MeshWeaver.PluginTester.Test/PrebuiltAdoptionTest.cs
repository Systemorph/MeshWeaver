using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MeshWeaver.Plugin.Packaging;
using MeshWeaver.PluginTester;
using Xunit;

namespace MeshWeaver.PluginTester.Test;

/// <summary>
/// 🚨 <b>The bake adopts a sealed NodeType assembly PER TYPE when it was compiled from exactly this
/// tree's inputs, and compiles everything else</b> (<c>compile --prebuilt</c>, MeshWeaver#8504).
///
/// <para>The combo verification of the largest instance compiled 320 NodeTypes before its gate could
/// start (run 47628472423: 1,079 s wall) and its job was killed before a verdict. Its reuse was
/// decided per PACKAGE by byte identity, so a package that differed from its seal only in a doc page
/// or an <c>index.json</c> was compiled whole, and so were the packages it needs installed although
/// their seals stood.</para>
///
/// <para>Every case bakes a real tree twice: once as the PRODUCER that seals it, once as the combo
/// that adopts. A fresh compile embeds its own PDB path, so an assembly that is byte-for-byte the
/// sealed one was adopted, and one that differs was compiled — the proof is in the bytes, not only in
/// the log line.</para>
/// </summary>
public sealed class PrebuiltAdoptionTest(ITestOutputHelper output) : IDisposable
{
    private static readonly Regex Summary = new(
        @"bake: prebuilt: (?<adopted>\d+) of (?<total>\d+) NodeType\(s\) adopted", RegexOptions.Compiled);

    private readonly string root = Path.Combine(Path.GetTempPath(), "mw-prebuilt-" + Guid.NewGuid().ToString("N"));

    private string Repo => Path.Combine(root, "repo");

    /// <summary>Deletes the case's scratch tree.</summary>
    public void Dispose()
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        catch (IOException) { /* best effort */ }
        catch (UnauthorizedAccessException) { /* best effort */ }
    }

    /// <summary>A package that differs from its seal only in a doc page and its <c>index.json</c> —
    /// what made the package plan rebuild 20 packages — compiles NOTHING: every type is the seal's.</summary>
    [Fact(Timeout = 300_000)]
    public void ADocOnlyDifference_AdoptsEveryType()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        WriteTree();
        var seal = Seal();
        Write("App/Guide.md", "# Guide\n\nRewritten after the seal.");
        Write("App/index.json", Index("App", "The app — description edited after the seal."));

        var (adopted, total, dlls) = Bake("b1", seal);

        Assert.Equal((3, 3), (adopted, total));
        Assert.Equal(DllsIn(seal), dlls);
    }

    /// <summary>A source change in ONE NodeType compiles that type and nothing else — the package it
    /// belongs to and the package it needs installed keep every other sealed assembly.</summary>
    [Fact(Timeout = 300_000)]
    public void ASourceChangeInOneType_CompilesOnlyThatType()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        WriteTree();
        var seal = Seal();
        Write("App/B/Source/B.cs", "public record B { public string Name { get; init; } = string.Empty; public int Changed { get; init; } }");

        var (adopted, total, dlls) = Bake("b1", seal);
        var sealedDlls = DllsIn(seal);

        Assert.Equal((2, 3), (adopted, total));
        Assert.NotEqual(sealedDlls["App/B"], dlls["App/B"]);
        Assert.Equal(sealedDlls["App/A"], dlls["App/A"]);
        Assert.Equal(sealedDlls["Lib/Core"], dlls["Lib/Core"]);
    }

    /// <summary>A change to a type's TEST source compiles that type: the test queries resolve into
    /// the same source set the fingerprint is taken over (<c>NodeSet.ResolveSources</c> expands the
    /// sources AND the tests), so a sealed assembly carrying the old test code is never adopted.</summary>
    [Fact(Timeout = 300_000)]
    public void ATestSourceChange_CompilesThatType()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        WriteTree();
        var seal = Seal();
        Write("App/B/Test/BTests.cs", "public static class BTests { public static void Named() { _ = new B().Name.Length; } }");

        var (adopted, total, dlls) = Bake("b1", seal);
        var sealedDlls = DllsIn(seal);

        Assert.Equal((2, 3), (adopted, total));
        Assert.NotEqual(sealedDlls["App/B"], dlls["App/B"]);
        Assert.Equal(sealedDlls["App/A"], dlls["App/A"]);
    }

    /// <summary>A change to a SHARED source compiles every type whose inputs read it (the true
    /// dependents) and adopts the rest — including the type in the very package that owns it.</summary>
    [Fact(Timeout = 300_000)]
    public void ASharedSourceChange_CompilesItsReaders_AndAdoptsTheRest()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        WriteTree();
        var seal = Seal();
        Write("Lib/Shared/Source/Helper.cs", "public static class Helper { public static int Answer() => 43; }");

        var (adopted, total, dlls) = Bake("b1", seal);
        var sealedDlls = DllsIn(seal);

        Assert.Equal((2, 3), (adopted, total));
        Assert.NotEqual(sealedDlls["App/A"], dlls["App/A"]);
        Assert.Equal(sealedDlls["App/B"], dlls["App/B"]);
        Assert.Equal(sealedDlls["Lib/Core"], dlls["Lib/Core"]);
    }

    /// <summary>🚨 The CLOSURE case: the combo stages a rebuilt package together with what it needs
    /// installed, and that dependency was sealed by ANOTHER lane (its own seal directory). Its types
    /// are adopted from that seal, not compiled again.</summary>
    [Fact(Timeout = 300_000)]
    public void AStagedDependencyWhoseSealStands_IsNotRecompiled()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        WriteTree();
        var full = Seal();
        // Two producing lanes: Lib's seal and App's seal in separate directories, as the lander
        // fetches them per source.
        var libSeal = Path.Combine(root, "seal-lib");
        var appSeal = Path.Combine(root, "seal-app");
        Directory.CreateDirectory(libSeal);
        Directory.CreateDirectory(appSeal);
        File.Copy(Path.Combine(full, "Lib.zip"), Path.Combine(libSeal, "Lib.zip"));
        File.Copy(Path.Combine(full, "App.zip"), Path.Combine(appSeal, "App.zip"));
        Write("App/A/Source/A.cs", "public record A { public int Answer() => Helper.Answer() + 1; }");

        var (adopted, total, dlls) = Bake("b1", libSeal, appSeal);

        Assert.Equal((2, 3), (adopted, total));
        Assert.Equal(DllsIn(full)["Lib/Core"], dlls["Lib/Core"]);
        Assert.Equal(DllsIn(full)["App/B"], dlls["App/B"]);
    }

    /// <summary>🚨 NEVER adopted, each for its own reason: a definition whose configuration changed
    /// (the fingerprint covers sources, not the definition — the byte check does), a seal keyed to
    /// another framework identity, and an entry whose recorded fingerprint differs. Each compiles.</summary>
    [Fact(Timeout = 300_000)]
    public void AMismatch_IsNeverAdopted()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        WriteTree();
        var seal = Seal();
        // 1. App/B: same sources, another configuration lambda.
        Write("App/B.json", NodeType("App", "B", configuration: "config => config.WithContentType<B>()"));
        // 2. Lib's whole seal re-keyed to another identity.
        RewriteManifest(Path.Combine(seal, "Lib.zip"), m => m["frameworkMvid"] = "c0ffee00");
        // 3. App/A's recorded fingerprint no longer names this tree's sources.
        RewriteManifest(Path.Combine(seal, "App.zip"), m =>
        {
            Assert.True(m["assemblies"] is JsonArray, "the manifest lists no assemblies");
            foreach (var assembly in m["assemblies"] is JsonArray assemblies ? assemblies : [])
                if (assembly is JsonObject entry && (string?)entry["nodePath"] == "App/A")
                    entry["sourceFingerprint"] = "0000000000000000";
        });

        var (adopted, total, dlls) = Bake("b1", seal, out var log);
        var sealedDlls = DllsIn(seal);

        Assert.Equal((0, 3), (adopted, total));
        Assert.All(new[] { "App/A", "App/B", "Lib/Core" }, p => Assert.NotEqual(sealedDlls[p], dlls[p]));
        Assert.Contains("1 another framework identity", log);
        Assert.Contains("1 different definition", log);
        Assert.Contains("1 different sources", log);
    }

    /// <summary>An adopted type carries no warning measurement, so a bake whose warning ratchets are
    /// ENFORCED refuses the option rather than reading adopted types as "compiled clean".</summary>
    [Fact]
    public void AnEnforcedWarningBaseline_RefusesPrebuilts()
    {
        WriteTree();
        var report = TreeBake.Run(new TreeBake.Options
        {
            RepoRoot = Repo,
            OutputDirectory = Path.Combine(root, "refused"),
            Output = TextWriter.Null,
            Warnings = new WarningBaseline([], Enforced: true),
            PrebuiltDirectories = [Path.Combine(root, "no-such-seal")],
        });
        Assert.Contains("ENFORCED warning baseline", report.FatalError);
    }

    /// <summary>The tester DECLARES the capability the combo verifier reads before it passes
    /// <c>--prebuilt</c> — and the verifier's reader finds it in the shipped assembly.</summary>
    [Fact]
    public void TheTesterDeclaresTheCapability_TheVerifierReads()
    {
        Assert.Equal(PrebuiltAdoption.CapabilityKey, MeshWeaver.ComboVerifier.TesterCapabilities.Key);
        Assert.Equal(PrebuiltAdoption.CapabilityValue, MeshWeaver.ComboVerifier.TesterCapabilities.CompilePrebuilt);
        var tester = Path.Combine(AppContext.BaseDirectory, "mw-plugin-test.dll");
        Assert.Contains(
            MeshWeaver.ComboVerifier.TesterCapabilities.CompilePrebuilt,
            MeshWeaver.ComboVerifier.TesterCapabilities.Read(tester));
        // …and the cross-run compile cache, under the same key (MeshWeaver#8504).
        Assert.Equal(CompileCache.CapabilityValue, MeshWeaver.ComboVerifier.TesterCapabilities.CompileCache);
        Assert.Contains(
            MeshWeaver.ComboVerifier.TesterCapabilities.CompileCache,
            MeshWeaver.ComboVerifier.TesterCapabilities.Read(tester));
        // An assembly that declares nothing (this test assembly) and a missing file: no capability.
        Assert.Empty(MeshWeaver.ComboVerifier.TesterCapabilities.Read(typeof(PrebuiltAdoptionTest).Assembly.Location));
        Assert.Empty(MeshWeaver.ComboVerifier.TesterCapabilities.Read(Path.Combine(root, "absent.dll")));
    }

    // ── helpers ─────────────────────────────────────────────────────────────────────────────

    /// <summary>The producer: bakes the CURRENT tree and returns its output directory (the seal).</summary>
    private string Seal()
    {
        var directory = Path.Combine(root, "seal");
        var report = TreeBake.Run(new TreeBake.Options
        {
            RepoRoot = Repo,
            OutputDirectory = directory,
            Output = TextWriter.Null,
        });
        Assert.Null(report.FatalError);
        Assert.All(report.Types, t => Assert.Null(t.Error));
        Assert.Equal(3, report.Types.Length);
        return directory;
    }

    private (int Adopted, int Total, SortedDictionary<string, string> Dlls) Bake(string name, params string[] seals) =>
        Bake(name, seals, out _);

    private (int Adopted, int Total, SortedDictionary<string, string> Dlls) Bake(string name, string seal, out string log) =>
        Bake(name, [seal], out log);

    private (int Adopted, int Total, SortedDictionary<string, string> Dlls) Bake(
        string name, string[] seals, out string log)
    {
        var directory = Path.Combine(root, name);
        var writer = new StringWriter();
        var report = TreeBake.Run(new TreeBake.Options
        {
            RepoRoot = Repo,
            OutputDirectory = directory,
            Output = writer,
            PrebuiltDirectories = seals,
        });
        log = writer.ToString();
        output.WriteLine(log);
        Assert.Null(report.FatalError);
        Assert.All(report.Types, t => Assert.Null(t.Error));
        var match = Summary.Match(log);
        Assert.True(match.Success, "the bake printed no prebuilt summary line");
        return (int.Parse(match.Groups["adopted"].Value), int.Parse(match.Groups["total"].Value), DllsIn(directory));
    }

    /// <summary>Every assembly of every bundle in <paramref name="directory"/>, by NodeType path → bytes.</summary>
    private static SortedDictionary<string, string> DllsIn(string directory)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var zip in Directory.EnumerateFiles(directory, "*.zip"))
            foreach (var payload in BundleReader.ReadFile(zip).Assemblies)
                result[payload.NodePath] = Convert.ToBase64String(payload.Assembly);
        return result;
    }

    private static void RewriteManifest(string bundle, Action<JsonObject> change)
    {
        using var archive = ZipFile.Open(bundle, ZipArchiveMode.Update);
        var entry = archive.GetEntry(NuGetPackageWriter.ManifestEntry);
        Assert.NotNull(entry);
        JsonObject? manifest;
        using (var reader = new StreamReader(entry.Open()))
            manifest = JsonNode.Parse(reader.ReadToEnd()) as JsonObject;
        Assert.NotNull(manifest);
        change(manifest);
        entry.Delete();
        using var writer = new StreamWriter(archive.CreateEntry(NuGetPackageWriter.ManifestEntry).Open());
        writer.Write(manifest.ToJsonString());
    }

    /// <summary>Two packages: <c>Lib</c> (a NodeType <c>Core</c> and a shared source folder) and
    /// <c>App</c> (NodeType <c>A</c> reading Lib's shared source, NodeType <c>B</c> on its own, and a
    /// guide page).</summary>
    private void WriteTree()
    {
        Write("Lib/index.json", Index("Lib", "The library."));
        Write("Lib/Shared/Source/Helper.cs", "public static class Helper { public static int Answer() => 42; }");
        Write("Lib/Core.json", NodeType("Lib", "Core"));
        Write("Lib/Core/Source/Core.cs", "public record Core { public string Name { get; init; } = string.Empty; }");

        Write("App/index.json", Index("App", "The app."));
        Write("App/Guide.md", "# Guide\n\nHow to use the app.");
        Write("App/A.json", NodeType("App", "A", shared: "shared=@Lib/Shared/Source"));
        Write("App/A/Source/A.cs", "public record A { public int Answer() => Helper.Answer(); }");
        Write("App/B.json", NodeType("App", "B"));
        Write("App/B/Source/B.cs", "public record B { public string Name { get; init; } = string.Empty; }");
        Write("App/B/Test/BTests.cs", "public static class BTests { public static void Named() { _ = new B().Name; } }");
    }

    private static string Index(string id, string description) =>
        $$$"""{"$type":"MeshNode","id":"{{{id}}}","namespace":"","path":"{{{id}}}","mainNode":"{{{id}}}","name":"{{{id}}}","nodeType":"Space","state":"Active","content":{"$type":"PluginManifest","description":"{{{description}}}"}}""";

    private static string NodeType(string package, string id, string? shared = null, string? configuration = null)
    {
        var sources = shared is null
            ? "\"namespace:Source scope:subtree\""
            : $"\"namespace:Source scope:subtree\",\"{shared}\"";
        var config = configuration ?? $"config => config.WithContentType<{id}>().AddDefaultLayoutAreas()";
        return $$$"""{"$type":"MeshNode","id":"{{{id}}}","namespace":"{{{package}}}","path":"{{{package}}}/{{{id}}}","mainNode":"{{{package}}}/{{{id}}}","name":"{{{id}}}","nodeType":"NodeType","state":"Active","content":{"$type":"NodeTypeDefinition","description":"probe","configuration":"{{{config}}}","includeGlobalTypes":true,"sources":[{{{sources}}}]}}""";
    }

    private void Write(string relative, string content)
    {
        var full = Path.Combine(Repo, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)
            ?? throw new ArgumentException($"'{full}' has no parent directory", nameof(relative)));
        File.WriteAllText(full, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }
}
