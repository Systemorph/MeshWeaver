using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Plugin.Packaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 <b>A bundle entry a newer module version of the same NodeType supersedes in one pass is not
/// seeded</b> (Systemorph/MeshWeaver.Plugins#7878). A package that moved between repositories leaves
/// its old source's sealed publication behind, so one pass reads the same NodeType from two
/// bundles: the old source's at the version it left with, and the new source's at the current one.
/// The pure rule is pinned with a negative control for each way it could over-match, and one pass
/// over two real bundles shows the older entry is never attempted — whatever order the walk reads
/// the bundles in.
/// </summary>
public class ASupersededBundleEntryIsNotSeededTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Identity = "identity-a";

    private static BundleReader.Manifest Manifest(string? version, params string[] types)
        => new(Plugin: "Widget", Version: version, FrameworkMvid: Identity,
            Assemblies: [.. types.Select(t => new BundleReader.AssemblyRef(t, t.Replace('/', '.') + ".dll"))]);

    [Fact]
    public void AnOlderEntryOfTheSameType_IsSuperseded_TheNewerIsNot()
    {
        var superseded = ShippedPrebuiltBundles.SupersededEntries(
        [
            ("crm/old.zip", Manifest("4.0.10", "Crm/Currency", "Crm/OnlyHere")),
            ("plugins/new.zip", Manifest("4.13.1", "Crm/Currency")),
        ]);

        superseded.Keys.ToList().Should().Equal(["crm/old.zip"]);
        superseded["crm/old.zip"].ToList().Should().Equal(["Crm/Currency"],
            "4.13.1 is newer than 4.0.10 by number, not by string (\"4.0.10\" > \"4.13.1\" ordinally)");
        superseded.ContainsKey("plugins/new.zip").Should().BeFalse("control: the newest entry is never superseded");
    }

    [Fact]
    public void EqualOrUnknownVersions_AndBundlesWithNoIdentity_SupersedeNothing()
    {
        ShippedPrebuiltBundles.SupersededEntries(
            [("a.zip", Manifest("2.0.0", "T/X")), ("b.zip", Manifest("2.0.0", "T/X"))])
            .Should().BeEmpty("equal versions keep both, exactly as before");
        ShippedPrebuiltBundles.SupersededEntries(
            [("a.zip", Manifest(null, "T/X")), ("b.zip", Manifest("2.0.0", "T/X"))])
            .Should().BeEmpty("an entry whose version is unknown is not older");
        ShippedPrebuiltBundles.SupersededEntries(
            [("a.zip", Manifest("1.0.0", "T/X")), ("b.zip", Manifest("2.0.0", "T/Y"))])
            .Should().BeEmpty("different NodeTypes never supersede each other");
        ShippedPrebuiltBundles.SupersededEntries(
            [("a.zip", Manifest("1.0.0", "T/X")),
             ("b.zip", Manifest("2.0.0", "T/X") with { FrameworkMvid = null })])
            .Should().BeEmpty("a bundle that states no framework identity takes no part in the rule");
        ShippedPrebuiltBundles.SupersededEntries([("a.zip", null), ("b.zip", Manifest("2.0.0", "T/X"))])
            .Should().BeEmpty("an unreadable manifest supersedes nothing and is superseded by nothing");
        ShippedPrebuiltBundles.SupersededEntries(
            [("a.zip", Manifest("1.0.0", "T/X")),
             ("b.zip", Manifest("2.0.0", "T/X") with { FrameworkMvid = "identity-b" })])
            .Should().BeEmpty("a rival of ANOTHER framework identity is judged by another gate and supersedes nothing");
        ShippedPrebuiltBundles.SupersededEntries(
            [("a.zip", Manifest("1.0.0", "T/X")), ("a.zip", Manifest("1.0.0", "T/X")), ("b.zip", Manifest("2.0.0", "T/X"))])
            .Should().ContainKey("a.zip", "control: a bundle listed twice is still judged, and the rule does not fault");
        ShippedPrebuiltBundles.SupersededEntries(
            [("a.zip", Manifest("1.0.0", "T/X")), ("b.zip", Manifest("1.0.1-ci.5", "T/X"))])
            .Should().ContainKey("a.zip", "control: a pre-release suffix still reads as its numeric version");
    }

    [Fact]
    public void ComparableModuleVersion_ReadsTheNumericCore()
    {
        ShippedPrebuiltBundles.ComparableModuleVersion("4.13.1").Should().Be(new Version(4, 13, 1));
        ShippedPrebuiltBundles.ComparableModuleVersion("4.13.1+abc").Should().Be(new Version(4, 13, 1));
        ShippedPrebuiltBundles.ComparableModuleVersion(null).Should().BeNull();
        ShippedPrebuiltBundles.ComparableModuleVersion("next").Should().BeNull();
    }

    private IMeshService MeshService => Mesh.ServiceProvider.GetRequiredService<IMeshService>();

    private static byte[] AssemblyBytes() =>
        File.ReadAllBytes(typeof(ASupersededBundleEntryIsNotSeededTest).Assembly.Location);

    private static void Stage(string dir, string file, string version, string typePath)
    {
        using var stream = File.Create(Path.Combine(dir, file));
        BundleWriter.Write(
            stream, plugin: "Widget", version: version,
            frameworkMvid: PrebuiltAssemblySeeder.LiveFrameworkMvid,
            assemblies: [new BundleWriter.AssemblyEntry(typePath, () => new MemoryStream(AssemblyBytes()))]);
    }

    /// <summary>
    /// One pass over two real bundles naming one NodeType. The OLDER bundle sorts LAST, so without
    /// the rule it would be seeded after the newer one and the record would end on the older
    /// version. With the rule only the newer entry is attempted: one assembly covered, and the
    /// record names the newer module version.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task OnePass_SeedsOnlyTheNewerEntry()
    {
        var ct = TestContext.Current.CancellationToken;
        var typePath = $"{TestPartition}/Moved{Guid.NewGuid().ToString("N")[..8]}";
        var dir = Path.Combine(Path.GetTempPath(), "mw-superseded-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(dir);
        try
        {
            Stage(dir, "a-new.zip", "2.0.0", typePath);
            Stage(dir, "z-old.zip", "1.0.0", typePath);

            await MeshService.CreateNode(MeshNode.FromPath(typePath) with
                {
                    Name = typePath,
                    NodeType = MeshNode.NodeTypePath,
                    State = MeshNodeState.Active,
                    Content = new NodeTypeDefinition { Description = "moved package", Configuration = "config => config" },
                })
                .Should().Within(TestTimeouts.Convergence).Emit("the NodeType must exist", ct);
            await Observable.Timer(TimeSpan.Zero, TimeSpan.FromMilliseconds(100))
                .SelectMany(_ => MeshService.Query<MeshNode>(MeshQueryRequest.FromQuery(MeshWideQuery.OfType(MeshNode.NodeTypePath))).Take(1))
                .Where(change => change.Items.Any(n => string.Equals(n.Path, typePath, StringComparison.OrdinalIgnoreCase)))
                .Take(1)
                .Should().Within(TestTimeouts.CrossSilo).Emit("the pass enumerates the catalog", ct);

            (await ShippedPrebuiltBundles.SeedAll(Mesh, dir, null)
                    .Should().Within(TestTimeouts.CrossSilo).Emit("the pass completes", ct))
                .Should().Be(1, "only the newer entry is attempted; the superseded one is not seeded");

            var adopted = await Observable.Timer(TimeSpan.Zero, TimeSpan.FromMilliseconds(100))
                .SelectMany(_ => MeshService.Query<MeshNode>(MeshQueryRequest.FromQuery(MeshWideQuery.OfType(MeshNode.NodeTypePath))).Take(1))
                .Select(change => change.Items
                    .FirstOrDefault(n => string.Equals(n.Path, typePath, StringComparison.OrdinalIgnoreCase))
                    ?.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions)?.AdoptedModuleVersion)
                .Where(v => v is not null)
                .Take(1)
                .Should().Within(TestTimeouts.Convergence).Emit("the record names the adopted module version", ct);
            adopted.Should().Be("2.0.0", "the record serves the newer build, never the older one read after it");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
