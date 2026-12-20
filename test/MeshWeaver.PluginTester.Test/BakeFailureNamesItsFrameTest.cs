#pragma warning disable CS1591

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace MeshWeaver.PluginTester.Test;

/// <summary>
/// DIAGNOSTICS ONLY - Systemorph/MeshWeaver#9387. A NodeType the compile bake fails on used to be
/// reported by its exception MESSAGE alone: <c>compile: RED Claims/Claim - NullReferenceException:
/// Object reference not set to an instance of an object.</c> names no stage and no frame, so which
/// line dereferenced null could not be read from any CI log. The bake log now carries the stack of
/// an exception the compiler does not raise on purpose. A <c>CompilationException</c> - Roslyn's
/// own diagnostics, already a complete message - stays as short as it was.
///
/// <para>This pins ONLY what the log carries. The verdict, <c>TypeResult.Error</c>, the exit code
/// and the bundles are asserted by the neighbouring bake tests and are untouched.</para>
/// </summary>
public class BakeFailureNamesItsFrameTest(ITestOutputHelper output)
{
    private const string WidgetIndexJson =
        """{"$type":"MeshNode","id":"Widget","namespace":"","path":"Widget","mainNode":"Widget","name":"Widget Plugin","nodeType":"Space","state":"Active","content":{"$type":"PluginManifest","description":"A widget plugin."}}""";

    private const string UnresolvableSource =
        """
        #r "nuget:This.Package.Does.Not.Exist.Anywhere, 999.999.999"

        public record Unresolvable
        {
            public int Answer() => 1;
        }
        """;

    private static string NodeTypeJson(string name) =>
        $$$"""{"$type":"MeshNode","id":"{{{name}}}","namespace":"Widget","path":"Widget/{{{name}}}","mainNode":"Widget/{{{name}}}","name":"{{{name}}}","nodeType":"NodeType","state":"Active","content":{"$type":"NodeTypeDefinition","description":"{{{name}}}","configuration":"config => config.WithContentType<{{{name}}}>()","includeGlobalTypes":true}}""";

    [Fact(Timeout = 300_000)]
    public void AFailureThatIsNotACompilationException_LogsItsStack_AndACompilationExceptionDoesNot()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var repo = TempDirectory("mw-bake-frame");
        var bakeDir = TempDirectory("mw-bake-frame-out");
        var log = new StringWriter();
        try
        {
            Write(repo, "Widget/index.json", WidgetIndexJson);
            // Roslyn rejects this source: the verdict is a CompilationException, whose message is complete.
            Write(repo, "Widget/Syntax.json", NodeTypeJson("Syntax"));
            Write(repo, "Widget/Syntax/Source/Syntax.cs", "public record Syntax { this does not compile }");
            // A package nobody has: the NuGet resolver faults - an exception the compiler does not raise on purpose.
            Write(repo, "Widget/Unresolvable.json", NodeTypeJson("Unresolvable"));
            Write(repo, "Widget/Unresolvable/Source/Unresolvable.cs", UnresolvableSource);

            var report = TreeBake.Run(new TreeBake.Options
            {
                RepoRoot = repo,
                OutputDirectory = bakeDir,
                Output = log,
            });
            output.WriteLine(log.ToString());

            Assert.Null(report.FatalError);
            var syntax = Assert.Single(report.Types, t => t.NodePath == "Widget/Syntax");
            var unresolvable = Assert.Single(report.Types, t => t.NodePath == "Widget/Unresolvable");
            Assert.False(syntax.Success);
            Assert.False(unresolvable.Success);
            Assert.NotNull(syntax.Error);
            Assert.StartsWith("CompilationException:", syntax.Error, StringComparison.Ordinal);
            var error = unresolvable.Error;
            Assert.NotNull(error);
            Assert.False(
                error.StartsWith("CompilationException:", StringComparison.Ordinal),
                "the unresolvable package must fail with an exception the compiler does not raise on purpose: " + unresolvable.Error);

            var lines = log.ToString().Split('\n').Select(l => l.TrimEnd('\r')).ToList();

            // A CompilationException: its message, and no stack.
            var syntaxBlock = BlockOf(lines, "Widget/Syntax");
            Assert.NotEmpty(syntaxBlock);
            Assert.DoesNotContain(syntaxBlock, l => l.StartsWith("   stack of ", StringComparison.Ordinal));

            // Anything else: the same lines as before, then the stack - a header naming the exception's type, then its frames.
            var failureType = error.Split(':')[0];
            var block = BlockOf(lines, "Widget/Unresolvable");
            var header = block.IndexOf($"   stack of {failureType}:");
            Assert.True(header >= 0, $"no 'stack of {failureType}:' line in the failing type's block:\n" + string.Join("\n", block));
            Assert.Contains(block.Skip(header + 1), l => l.StartsWith("   at ", StringComparison.Ordinal));
        }
        finally
        {
            Cleanup(repo);
            Cleanup(bakeDir);
        }
    }

    /// <summary>The lines the bake printed for one failing type: after its <c>RED</c> line, up to the next type's or the bake's summary.</summary>
    private static List<string> BlockOf(List<string> lines, string nodePath) =>
    [
        .. lines
            .SkipWhile(l => l != $"   RED {nodePath}")
            .Skip(1)
            .TakeWhile(l => !l.StartsWith("   RED ", StringComparison.Ordinal)
                            && !l.StartsWith("bake: ", StringComparison.Ordinal)),
    ];

    private static string TempDirectory(string prefix) =>
        Path.Combine(Path.GetTempPath(), prefix + "-" + Guid.NewGuid().ToString("N"));

    private static void Write(string root, string relative, string content)
    {
        var full = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        var directory = Path.GetDirectoryName(full);
        Assert.NotNull(directory);
        Directory.CreateDirectory(directory);
        File.WriteAllText(full, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static void Cleanup(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // A leftover fixture costs disk, never correctness.
        }
    }
}
