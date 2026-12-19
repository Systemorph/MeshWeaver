using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using MeshWeaver.Compiler;
using MeshWeaver.Plugin.Packaging;
using MeshWeaver.PluginCatalog;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 <b>A moved package's old module bundle is not a second producer</b>
/// (Systemorph/MeshWeaver.Plugins#7936). A package that moved between repositories leaves its old
/// source's sealed publication behind, so one framework identity's sealed set reached its module
/// from two sources at two builds: the new source's bundle at the current version and the old one
/// at the version it had when it moved. The observation read that as a <c>module X:</c> conflict
/// and every package binding X was held as <see cref="PackageAvailabilityKind.SealedSetInconsistent"/>
/// until the old publication was retired by hand.
///
/// <para>The rule: a module bundle whose declared module another bundle declares at a STRICTLY
/// newer version is left out of the set whole (riding copies included). Each way it could
/// over-match has a negative control: equal versions, an unknown version, and a divergent riding
/// copy in the bundle that is KEPT all still conflict.</para>
/// </summary>
public class AMovedPackagesOldModuleBundleIsNotASecondProducerTest
{
    private const string Identity = "s7936supersede00000000000000000";
    private const string Version = "4.0.7936";
    private const string Module = "MeshWeaver.ProbeModule";
    private const string Sibling = "MeshWeaver.ProbeSibling";
    private const string Bundle = "Widget";
    private const string NewSource = "plugins";
    private const string OldSource = "satellite";

    private static readonly System.Reflection.Assembly NewBuild = typeof(ReleaseAvailability).Assembly;
    private static readonly System.Reflection.Assembly OldBuild = typeof(CompiledDependencies).Assembly;
    private static readonly System.Reflection.Assembly SiblingA = typeof(BundleReader).Assembly;
    private static readonly System.Reflection.Assembly SiblingB = typeof(ShippedPrebuiltBundles).Assembly;

    private static string MvidOf(System.Reflection.Assembly assembly) =>
        CompiledDependencies.MvidScheme + assembly.ManifestModule.ModuleVersionId.ToString("N");

    // ── one observation over real bundles ───────────────────────────────────────────────────────

    /// <summary>The newer source wins whichever source the walk reads first — the old satellite
    /// sorts AFTER "plugins" here and BEFORE it when the names are swapped.</summary>
    [Theory]
    [InlineData(NewSource, OldSource)]
    [InlineData("zz-new", "aa-old")]
    public void TheNewerVersion_IsTheModule_AndNoConflictIsReported(string newSource, string oldSource)
    {
        var root = Root(
            (newSource, "4.7.3", NewBuild, null, null),
            (oldSource, "4.4.1", OldBuild, null, null));
        try
        {
            var observation = PublishedBundleCatalogue.Read(root, Version);
            var modules = observation.Artifacts.Modules!;

            Assert.Empty(modules.Conflicts);
            Assert.Null(modules.Refusal);
            Assert.Equal(MvidOf(NewBuild), modules.MvidByModule[Module]);
            Assert.Contains(Path.Combine(Identity, newSource), modules.BundlePathByModule[Module], StringComparison.Ordinal);

            var verdict = ReleaseAvailability.IsUpdatable(
                observation.Target, [new RequiredPackage(Bundle, Bundle)], observation.Artifacts);
            Assert.True(verdict.IsUpdatable, verdict.HoldReason);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Negative control: EQUAL versions at two builds decide nothing — still a conflict.</summary>
    [Fact]
    public void EqualVersions_AtTwoBuilds_StillConflict()
    {
        var root = Root(
            (NewSource, "4.7.3", NewBuild, null, null),
            (OldSource, "4.7.3", OldBuild, null, null));
        try
        {
            var modules = PublishedBundleCatalogue.Read(root, Version).Artifacts.Modules!;
            var conflict = Assert.Single(modules.Conflicts);
            Assert.StartsWith($"module {Module}:", conflict, StringComparison.Ordinal);
            Assert.DoesNotContain(Module, modules.MvidByModule.Keys);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Negative control: a bundle that states NO version is never superseded, and it
    /// supersedes nothing — unknown is not older.</summary>
    [Fact]
    public void AnUnknownVersion_StillConflicts()
    {
        var root = Root(
            (NewSource, "4.7.3", NewBuild, null, null),
            (OldSource, null, OldBuild, null, null));
        try
        {
            var modules = PublishedBundleCatalogue.Read(root, Version).Artifacts.Modules!;
            Assert.Single(modules.Conflicts);
            Assert.DoesNotContain(Module, modules.MvidByModule.Keys);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>The superseded bundle's RIDING copies leave with it: they were built in the same old
    /// wave, so a sibling it carries at another build than the newer bundle's is no conflict.</summary>
    [Fact]
    public void ASupersededBundlesRidingCopy_LeavesWithIt()
    {
        var root = Root(
            (NewSource, "4.7.3", NewBuild, SiblingA, null),
            (OldSource, "4.4.1", OldBuild, SiblingB, null));
        try
        {
            var modules = PublishedBundleCatalogue.Read(root, Version).Artifacts.Modules!;
            Assert.Empty(modules.Conflicts);
            Assert.Equal(MvidOf(NewBuild), modules.MvidByModule[Module]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Negative control: a divergent riding copy between two bundles that are BOTH kept
    /// (two different modules) is still a conflict — supersession does not quiet the #3221 check.</summary>
    [Fact]
    public void ADivergentRideBetweenKeptBundles_StillConflicts()
    {
        var root = Root(
            (NewSource, "4.7.3", NewBuild, SiblingA, null),
            (OldSource, "1.0.0", OldBuild, SiblingB, "MeshWeaver.OtherModule"));
        try
        {
            var modules = PublishedBundleCatalogue.Read(root, Version).Artifacts.Modules!;
            var conflict = Assert.Single(modules.Conflicts);
            Assert.StartsWith($"module {Sibling}:", conflict, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ── the pure rule ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public void TheRule_SupersedesOnlyAStrictlyOlderDeclarationOfTheSameModule()
    {
        PublishedBundleCatalogue.ObservedModuleBundle B(string source, string module, string? version) =>
            new(source, source + ".module.nupkg", "/x/" + source, version,
                [new SealedModuleAssembly(module, "mvid:" + source, IsEntry: true)]);

        var newer = B("a", Module, "4.13.1");
        var older = B("b", Module, "4.4.1-ci.9");    // numeric: 4.13 > 4.4, suffix ignored
        var equal = B("c", Module, "4.13.1+abc");    // equal core version — kept
        var unknown = B("d", Module, "not-a-version");
        var otherModule = B("e", "MeshWeaver.Other", "0.1.0");

        var superseded = PublishedBundleCatalogue.SupersededModuleBundles(
            [older, newer, equal, unknown, otherModule]);

        var only = Assert.Single(superseded);
        Assert.Same(older, only.Key);
        Assert.Equal(Module, only.Value.Carried[0].Name);
        Assert.Equal(System.Version.Parse("4.13.1"), PublishedBundleCatalogue.ComparableModuleVersion(only.Value.Version));
    }

    // ── fixture ─────────────────────────────────────────────────────────────────────────────────

    private static string Root(
        params (string Source, string? Version, System.Reflection.Assembly Entry, System.Reflection.Assembly? Riding, string? ModuleName)[] sources)
        => RootCore(sources);

    /// <summary>
    /// One identity, one sealed publication per source, laid out as the publish lane writes it:
    /// the release marker, each source's module index + one module bundle carrying REAL assemblies
    /// (so the PE read answers genuine MVIDs), and a content bundle per source with its
    /// <c>_complete</c> sentinel. The first source's content bundle is <see cref="Bundle"/>, whose
    /// record binds <see cref="Module"/> at the first source's build.
    /// </summary>
    private static string RootCore(
        (string Source, string? Version, System.Reflection.Assembly Entry, System.Reflection.Assembly? Riding, string? ModuleName)[] sources)
    {
        var root = Path.Combine(Path.GetTempPath(), "mw-7936-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, PublishedBundleCatalogue.ReleaseMarkerDirectoryName));
        File.WriteAllText(
            Path.Combine(root, PublishedBundleCatalogue.ReleaseMarkerDirectoryName, Version), Identity);

        for (var i = 0; i < sources.Length; i++)
        {
            var (source, version, entry, riding, moduleName) = sources[i];
            var module = moduleName ?? Module;
            var sourceDir = Path.Combine(root, Identity, source);
            var modules = Path.Combine(sourceDir, PublishedBundleCatalogue.ModulesDirectoryName);
            Directory.CreateDirectory(modules);

            var versionJson = version is null ? "" : $$$""","version":"{{{version}}}" """.TrimEnd();
            var entries = new List<(string, byte[])>
            {
                (NuGetPackageWriter.ManifestEntry,
                    Encoding.UTF8.GetBytes($$$"""{"plugin":"Probe"{{{versionJson}}},"module":{"assemblyName":"{{{module}}}"}}""")),
                ($"{NuGetPackageWriter.ModuleFolder}/{module}.dll", File.ReadAllBytes(entry.Location)),
            };
            if (riding is not null)
                entries.Add(($"{NuGetPackageWriter.ModuleFolder}/{Sibling}.dll", File.ReadAllBytes(riding.Location)));
            WriteZip(Path.Combine(modules, "probe.module.nupkg"), [.. entries]);
            File.WriteAllText(
                Path.Combine(modules, PublishedBundleCatalogue.ModulesIndexFileName), "probe.module.nupkg\n");

            var content = i == 0 ? Bundle : Bundle + i;
            var manifest = new BundleReader.Manifest(
                content, "1.0", Identity,
                [
                    new BundleReader.AssemblyRef(content + "/Thing", content + "_Thing.dll",
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            [module] = MvidOf(entry),
                            [CompiledDependencies.ToolchainKey] = CompiledDependencies.MvidScheme + "toolchain",
                        }),
                ]);
            WriteZip(Path.Combine(sourceDir, content + ".zip"),
                (NuGetPackageWriter.ManifestEntry,
                    JsonSerializer.SerializeToUtf8Bytes(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web))));
            File.WriteAllText(
                Path.Combine(sourceDir, ShippedPrebuiltBundles.CompletionSentinelFileName), content + ".zip\n");
        }
        return root;
    }

    private static void WriteZip(string path, params (string Entry, byte[] Bytes)[] entries)
    {
        using var file = File.Create(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);
        foreach (var (entry, bytes) in entries)
        {
            using var stream = zip.CreateEntry(entry).Open();
            stream.Write(bytes);
        }
    }
}
