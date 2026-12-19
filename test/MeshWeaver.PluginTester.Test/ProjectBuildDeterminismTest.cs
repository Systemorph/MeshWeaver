using System.Text;
using Xunit;

namespace MeshWeaver.PluginTester.Test;

/// <summary>
/// 🔴 <b>One source, two workspaces, ONE build (#9292).</b> <c>build-project</c> kept the workspace's
/// absolute source and output paths in the emitted DLL and PDB — the PDB's document names, every
/// <c>[CallerFilePath]</c> constant and the DLL's CodeView pdb path — so the same commit built by two
/// hosts (or two runs in two temp directories) gave two content hashes and two deterministic MVIDs.
/// Per-module reuse and the clean-build comparison (MeshWeaver.Plugins Hosting/BuildQueue §7.2/§7.4)
/// then read the same build as two different ones.
///
/// <para>Every assertion reads the emitted FILES: equal bytes across two workspace directories, and
/// neither workspace path anywhere in them.</para>
/// </summary>
public class ProjectBuildDeterminismTest : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"mw-determinism-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        GC.SuppressFinalize(this);
    }

    private string AppDirectory()
    {
        var app = Path.Combine(_root, "_container");
        if (Directory.Exists(app))
            return app;
        Directory.CreateDirectory(app);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "mw-plugin-test.deps.json"),
            Path.Combine(app, "mw-plugin-test.deps.json"));
        File.Copy(Path.Combine(AppContext.BaseDirectory, "MeshWeaver.ShortGuid.dll"),
            Path.Combine(app, "MeshWeaver.ShortGuid.dll"));
        return app;
    }

    /// <summary>
    /// Writes the same checkout under <paramref name="workspace"/> (a root <c>Directory.Build.props</c>,
    /// so the source root is the workspace, as in a real checkout) and returns its entry project.
    /// </summary>
    private string Checkout(string workspace)
    {
        var root = Path.Combine(_root, workspace);
        Directory.CreateDirectory(Path.Combine(root, "src", "Lib"));
        File.WriteAllText(Path.Combine(root, "Directory.Build.props"), "<Project />");
        var project = Path.Combine(root, "src", "Lib", "Lib.csproj");
        File.WriteAllText(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(root, "src", "Lib", "Thing.cs"), """
            using System.Runtime.CompilerServices;
            namespace Lib;
            public static class Thing
            {
                public static string Where([CallerFilePath] string file = "") => file;
                public static string Here() => Where();
            }
            """);
        return project;
    }

    private async Task<(string Workspace, byte[] Dll, byte[] Pdb)> BuildIn(string workspace)
    {
        var entry = Checkout(workspace);
        var workspaceRoot = Path.Combine(_root, workspace);
        var report = await ProjectBuild.Run(new ProjectBuild.Options
        {
            EntryProjects = [entry],
            AppDirectory = AppDirectory(),
            // The output INSIDE the workspace: the more specific prefix must win over the source root.
            OutputDirectory = Path.Combine(workspaceRoot, "artifacts", "out"),
            Output = TextWriter.Null,
            MaxParallel = 1,
        }).Await(TestContext.Current.CancellationToken);
        report.FatalError.Should().BeNull();
        report.ExitCode.Should().Be(0);
        // Compiler-checked narrowing, no `!` (#9758): Assert.Fail is [DoesNotReturn].
        if (report.Projects.Single().Result is not { AssemblyPath: { } dll })
        {
            Assert.Fail("a green build must report its emitted assembly path");
            return default;
        }
        var pdb = Path.ChangeExtension(dll, ".pdb");
        File.Exists(pdb).Should().BeTrue("the builder emits a portable PDB beside the DLL");
        return (workspaceRoot, await File.ReadAllBytesAsync(dll, TestContext.Current.CancellationToken),
            await File.ReadAllBytesAsync(pdb, TestContext.Current.CancellationToken));
    }

    private static bool Contains(byte[] haystack, string needle) =>
        haystack.AsSpan().IndexOf(Encoding.UTF8.GetBytes(needle)) >= 0
        || haystack.AsSpan().IndexOf(Encoding.Unicode.GetBytes(needle)) >= 0;

    [Fact]
    public async Task SameSourceInTwoWorkspaces_EmitsIdenticalBytes()
    {
        var a = await BuildIn("workspace-a");
        var b = await BuildIn("workspace-b-with-a-longer-name");

        a.Dll.Should().Equal(b.Dll, "the DLL must not depend on where the checkout or the output sits (#9292)");
        a.Pdb.Should().Equal(b.Pdb, "the PDB must not depend on where the checkout or the output sits (#9292)");
    }

    [Fact]
    public async Task EmittedFiles_CarryNoWorkspacePath()
    {
        var a = await BuildIn("workspace-c");

        Contains(a.Dll, a.Workspace).Should().BeFalse("no absolute workspace path may reach the DLL (#9292)");
        Contains(a.Pdb, a.Workspace).Should().BeFalse("no absolute workspace path may reach the PDB (#9292)");
        // Positive control: the mapped form IS there, so the search reads the right encoding.
        Contains(a.Dll, "/_/src/Lib/Thing.cs").Should().BeTrue("[CallerFilePath] carries the mapped source path");
    }

    [Theory]
    [InlineData("/ws", "/ws/out", "/ws/out/Lib/Lib.pdb", "/_out/Lib/Lib.pdb")]
    [InlineData("/ws", "/ws/out", "/ws/src/Lib/Thing.cs", "/_/src/Lib/Thing.cs")]
    [InlineData("/ws", "/tmp/o", "/ws2/src/Thing.cs", "/ws2/src/Thing.cs")]
    public void WorkspacePathMap_MapsTheMoreSpecificPrefixFirst_AndNeverASiblingDirectory(
        string sourceRoot, string workRoot, string path, string expected)
    {
        // Reported SKIPPED on Windows, never a silent green (#9758): the cases are POSIX paths.
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the InlineData are POSIX paths; they cannot match Windows-built keys");
        var resolver = new Microsoft.CodeAnalysis.SourceFileResolver(
            [], null, ProjectBuild.WorkspacePathMap(sourceRoot, workRoot));
        resolver.NormalizePath(path, baseFilePath: null).Should().Be(expected);
    }
}
