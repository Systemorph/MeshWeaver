using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.GitSync;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.PluginTester.Test;

/// <summary>
/// The hosts a package declares (<c>content.hosts</c>) reach a consumer of the registry: read off the
/// package root, carried through the listing's wire form (MeshWeaver#9199). Before, the listing dropped
/// them and every consumer's host gate let the package through. Controls: a package that names none, and
/// a listing from a registry that predates the field.
/// </summary>
public class PackageHostsAreListedTest
{
    private static string Root(string id, string content) =>
        "{\"$type\":\"MeshNode\",\"id\":\"" + id + "\",\"namespace\":\"\",\"path\":\"" + id + "\",\"mainNode\":\""
        + id + "\",\"name\":\"" + id + "\",\"nodeType\":\"Store/Plugin\",\"state\":\"Active\",\"content\":" + content + "}";

    /// <summary>A list, a bare string and nothing at all, as an author may write them.</summary>
    [Fact(Timeout = 60_000)]
    public async Task TheDeclaredHosts_AreReadOffTheRoot_AndCrossTheWire()
    {
        var snapshot = new RepoSnapshot("0123456789abcdef0123456789abcdef01234567",
        [
            new RepoFile("MacOnly/index.json", Root("MacOnly", "{\"$type\":\"PluginContent\",\"hosts\":[\" mac \",\"\",7]}")),
            new RepoFile("Slip/index.json", Root("Slip", "{\"$type\":\"PluginContent\",\"hosts\":\"mac\"}")),
            new RepoFile("Any/index.json", Root("Any", "{\"$type\":\"PluginContent\"}")),
            new RepoFile("Malformed/index.json", Root("Malformed", "{\"$type\":\"PluginContent\",\"hosts\":[123]}")),
            new RepoFile("Empty/index.json", Root("Empty", "{\"$type\":\"PluginContent\",\"hosts\":[]}")),
        ]);
        var log = new Warnings();
        var source = new NodeRepoPackageSource((_, _, _, _) => Observable.Return(snapshot), repoUrl: "local", logger: log);
        var packages = await source.ListPackages("HEAD").FirstAsync().Await(TestContext.Current.CancellationToken);

        var received = PluginRegistryPayloads.ParseList(PluginRegistryPayloads.List(packages))
            .Packages.ToDictionary(p => p.Id);

        Assert.Equal(["mac"], received["MacOnly"].Hosts!);
        Assert.Equal(["mac"], received["Slip"].Hosts!);
        Assert.Null(received["Any"].Hosts);
        Assert.Null(received["Empty"].Hosts);
        Assert.Null(received["Malformed"].Hosts);
        Assert.Contains("Malformed/index.json", Assert.Single(log.Lines)); // named, never silently open
    }

    /// <summary>A registry that predates both members: any host, no defaults.</summary>
    [Fact]
    public void AListingWithoutTheField_RunsAnywhere()
    {
        var old = PluginRegistryPayloads.ParseList("{\"packages\":[{\"id\":\"MacOnly\"}]}");

        Assert.Null(old.Packages.Single().Hosts);
        Assert.True(PackageHosts.Runs(old.Packages.Single().Hosts, "linux"));
        Assert.Empty(old.DefaultPackages);
    }

    /// <summary>Only a stated difference closes the gate.</summary>
    [Theory]
    [InlineData("mac", "linux", false)]
    [InlineData("mac", " MAC ", true)]
    [InlineData("mac,linux", "linux", true)]
    [InlineData("mac", null, true)]
    [InlineData("mac", " ", true)]
    [InlineData("", "linux", true)]
    [InlineData(" ", "linux", true)]
    public void AStatedDifferenceClosesTheGate_AndNothingElse(string hosts, string? hostPlatform, bool runs) =>
        Assert.Equal(runs, PackageHosts.Runs(hosts.Split(','), hostPlatform));

    /// <summary>The declared order is kept, and a listing with nothing to say keeps its bytes.</summary>
    [Fact]
    public void ThePlansDefaults_CrossTheWireInOrder_AndAnEmptyListWritesNothing()
    {
        var listing = new RegistryListing { DefaultPackages = ["Voice", "Hosting"] };

        Assert.Equal(["Voice", "Hosting"],
            PluginRegistryPayloads.ParseList(PluginRegistryPayloads.List(listing)).DefaultPackages);
        Assert.Equal("{\"packages\":[]}", PluginRegistryPayloads.List(new RegistryListing()));
        Assert.Equal("{\"packages\":[]}", PluginRegistryPayloads.List(ImmutableList<PackageManifest>.Empty));
    }

    /// <summary>Keeps the warnings the listing writes.</summary>
    private sealed class Warnings : ILogger
    {
        private ImmutableList<string> lines = [];
        public IReadOnlyList<string> Lines => lines;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                ImmutableInterlocked.Update(ref lines, l => l.Add(formatter(state, exception)));
        }
    }
}
