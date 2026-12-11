using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using MeshWeaver.Compiler;
using MeshWeaver.Mesh;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// 🚨 A module that LANDS (restart-as-activation) is measured against what the NEXT boot binds: the
/// active landed generation of every sibling module, not the copy of that sibling this process has
/// loaded. Measured on the company instance 2026-12-11: the engine module 4.6.1 landed beside the
/// running 4.5.10, and the provider 4.1.1 built against 4.6 was refused for a type 4.6 adds — the
/// verdict named the LOADED 4.5.10 copy as where the type was looked up — so the provider and the
/// engine it needs could not land in one wave.
/// </summary>
public class ALandingIsMeasuredAgainstTheLandedSiblingNotTheLoadedOneTest : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "mw-nextboot-" + Guid.NewGuid().ToString("N"));
    private readonly string engine = "MeshWeaver.NextBootEngine" + Guid.NewGuid().ToString("N")[..8];

    /// <summary>Creates the per-test root.</summary>
    public ALandingIsMeasuredAgainstTheLandedSiblingNotTheLoadedOneTest() => Directory.CreateDirectory(root);

    /// <inheritdoc />
    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); }
        catch { /* temp cleanup */ }
        GC.SuppressFinalize(this);
    }

    private string OldEngine => """
        [assembly: System.Reflection.AssemblyVersion("4.5.10.0")]
        namespace MeshWeaver.NextBoot { public static class Lister { public static int Models() => 1; } }
        """;

    private string NewEngine => """
        [assembly: System.Reflection.AssemblyVersion("4.6.1.0")]
        namespace MeshWeaver.NextBoot
        {
            public static class Lister { public static int Models() => 1; }
            public sealed class PublishedPricing { public static int Rate() => 2; }
        }
        """;

    private const string Provider = """
        public static class ProviderProbe { public static int Go() => MeshWeaver.NextBoot.PublishedPricing.Rate(); }
        """;

    /// <summary>
    /// The production defect and its fix in one place: the running process holds the OLD engine in a
    /// module load context, the NEW engine is the landed active generation, and the provider needs a
    /// type only the new one has. Measured as the running process binds, it is refused naming the
    /// type (that is right for a live load); measured as the next boot binds, it lands.
    /// </summary>
    [Fact]
    public void AProviderNeedingTheLandedEngine_LandsAgainstTheNextBoot_WhileTheOldEngineIsLoaded()
    {
        var landed = Write("landed", engine, Emit(engine, NewEngine, References()));
        var provider = Write("provider", "MeshWeaver.NextBootProvider", Emit("MeshWeaver.NextBootProvider", Provider,
            [.. References(), MetadataReference.CreateFromFile(landed)]));
        var oldPath = Write("running", engine, Emit(engine, OldEngine, References()));

        var context = new AssemblyLoadContext("module:" + engine, isCollectible: true);
        try
        {
            var loaded = context.LoadFromAssemblyPath(oldPath);
            Assert.Contains(loaded, AppDomain.CurrentDomain.GetAssemblies());
            var probe = new[] { AppContext.BaseDirectory, Path.GetDirectoryName(landed)! };

            var now = ModulePlatformLink.Check(provider, ModulePlatformSurface.OfRunningProcess(probe), ModuleLinkOptions.WithMembers);
            Assert.False(now.MayLoad, "the running process binds the loaded 4.5.10 copy, which lacks the type");
            Assert.Contains("MeshWeaver.NextBoot.PublishedPricing", now.Report(), StringComparison.Ordinal);

            var next = ModulePlatformLink.Check(provider, ModulePlatformSurface.OfNextBoot(probe), ModuleLinkOptions.WithMembers);
            Assert.True(next.MayLoad, next.Report());
        }
        finally
        {
            context.Unload();
        }
    }

    /// <summary>
    /// Negative control: when the landed generation ALSO lacks the type, the next-boot surface still
    /// refuses the provider by name — the fix reads the right copy, it does not stop reading.
    /// </summary>
    [Fact]
    public void AProviderNeedingATypeNoGenerationHas_IsStillRefusedAgainstTheNextBoot()
    {
        var newer = Write("compiled-against", engine, Emit(engine, NewEngine, References()));
        var provider = Write("provider", "MeshWeaver.NextBootProvider", Emit("MeshWeaver.NextBootProvider", Provider,
            [.. References(), MetadataReference.CreateFromFile(newer)]));
        var landedOld = Write("landed", engine, Emit(engine, OldEngine, References()));
        var oldPath = Write("running", engine, Emit(engine, OldEngine, References()));

        var context = new AssemblyLoadContext("module:" + engine, isCollectible: true);
        try
        {
            context.LoadFromAssemblyPath(oldPath);
            var next = ModulePlatformLink.Check(provider,
                ModulePlatformSurface.OfNextBoot(AppContext.BaseDirectory, Path.GetDirectoryName(landedOld)!),
                ModuleLinkOptions.WithMembers);
            Assert.False(next.MayLoad);
            Assert.Contains("MeshWeaver.NextBoot.PublishedPricing", next.Report(), StringComparison.Ordinal);
        }
        finally
        {
            context.Unload();
        }
    }

    /// <summary>
    /// A PLATFORM-BOUND copy is never displaced: the loader binds the application's copy ahead of any
    /// module's, at this boot and the next, so a stale same-named file in a probe directory changes
    /// nothing — a module calling a platform type still links.
    /// </summary>
    [Fact]
    public void APlatformBoundCopy_IsNotDisplacedByAProbedFile()
    {
        var platformName = typeof(MeshWeaver.Reactive.ParallelReadExtensions).Assembly.GetName().Name!;
        Write("landed", platformName, Emit(platformName, """
            [assembly: System.Reflection.AssemblyVersion("4.0.0.0")]
            namespace MeshWeaver.Reactive { public static class AnOlderSurface { } }
            """, References(excluding: platformName)));
        var module = Write("module", "MeshWeaver.NextBootStatic", Emit("MeshWeaver.NextBootStatic", """
            using System;
            using MeshWeaver.Reactive;
            public static class Probe
            {
                public static IObservable<int> Both(IObservable<int> a, IObservable<int> b) => a.WhenBoth(b, (x, y) => x + y);
            }
            """, References()));

        var verdict = ModulePlatformLink.Check(module,
            ModulePlatformSurface.OfNextBoot(AppContext.BaseDirectory, Path.Combine(root, "landed")),
            ModuleLinkOptions.WithMembers);
        Assert.True(verdict.MayLoad, verdict.Report());
    }

    private static List<MetadataReference> References(string? excluding = null) =>
        [.. CompileReferences.Default.Where(r => r.Display is { } p && p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(Path.GetFileNameWithoutExtension(p), excluding, StringComparison.OrdinalIgnoreCase))];

    private string Write(string folder, string name, byte[] bytes)
    {
        var directory = Path.Combine(root, folder);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name + ".dll");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] Emit(string assemblyName, string source, IEnumerable<MetadataReference> references)
    {
        var compilation = CSharpCompilation.Create(assemblyName, [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var buffer = new MemoryStream();
        var result = compilation.Emit(buffer);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return buffer.ToArray();
    }
}
