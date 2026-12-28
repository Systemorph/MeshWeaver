#pragma warning disable CS1591

using System;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.GitSync;
using MeshWeaver.PluginCatalog;
using Xunit;

namespace MeshWeaver.PluginTester.Test;

/// <summary>
/// The catalog listing of a repository states each package's RELEASED version, and the registry's
/// anchor carries it on. Without it the anchor held no servable version for any package of a git
/// source, so the bundle index offered nobody a package the registry does not install itself. The
/// negative control: a package whose repository ships no version has no released version, never the
/// commit it was listed at.
/// </summary>
public class AListedPackageStatesItsReleasedVersionTest
{
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";

    private static RepoFile Root(string id) => new(id + "/index.json",
        "{\"$type\":\"MeshNode\",\"id\":\"" + id + "\",\"path\":\"" + id
        + "\",\"nodeType\":\"Store/Plugin\",\"content\":{\"$type\":\"PluginContent\"}}");

    [Fact(Timeout = 60_000)]
    public async Task TheLocksVersion_ReachesTheListing_AndTheAnchor()
    {
        var snapshot = new RepoSnapshot(Commit,
        [
            Root("Released"),
            new RepoFile("Released/manifest.lock", "{\"files\":{\"Released/index.json\":\"aa\"},\"moduleVersion\":\"bb\",\"version\":\"4.30.5\"}"),
            Root("Unreleased"),
        ]);
        var source = new NodeRepoPackageSource((_, _, _, _) => Observable.Return(snapshot), repoUrl: "local");

        var listed = (await source.ListPackages("HEAD").FirstAsync().Await(TestContext.Current.CancellationToken))
            .ToDictionary(p => p.Id);
        Assert.Equal("4.30.5", listed["Released"].ReleasedVersion);
        Assert.Equal("4.30.5", listed["Released"].Version);
        Assert.Null(listed["Unreleased"].ReleasedVersion);
        Assert.Equal(Commit, listed["Unreleased"].Version);

        using var anchor = new PackageOriginAnchor(
            () => [new ConfiguredPackageSource(source, "HEAD", "Plugins")], TimeSpan.FromMinutes(1), () => DateTimeOffset.UtcNow);
        var origins = (await anchor.Read().FirstAsync().Await(TestContext.Current.CancellationToken)).Origins;
        Assert.Equal("4.30.5", origins["Released"].ReleasedVersion);
        Assert.Null(origins["Unreleased"].ReleasedVersion);
    }
}
