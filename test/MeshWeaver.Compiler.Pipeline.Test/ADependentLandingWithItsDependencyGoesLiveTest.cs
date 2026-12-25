using System.Reactive.Linq;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// 🚨 <b>A module that needs its dependency's NEW build goes live beside it.</b>
///
/// <para>Measured 2026-12-24 on a portal: <c>MeshWeaver.AI</c> went live, and <c>MeshWeaver.Mcp</c>,
/// built against that very build, was refused in the same wave for lacking
/// <c>MeshWeaver.AI.Plugins.SearchLimit</c>. The refusal named the copy it had read: AI's BOOT
/// generation, superseded a moment earlier and still in the process until its readers let go. The
/// link probe took the first copy the process lists, so every wave after that refused Mcp again until
/// the pods were replaced.</para>
///
/// <para>The modules are real Roslyn emits installed through the real <c>MeshBuilder</c>, in their own
/// load contexts; the swap, the probe and the recycle are the production ones.</para>
/// </summary>
public sealed class ADependentLandingWithItsDependencyGoesLiveTest : MonolithMeshTestBase
{
    private const string Engine = "MeshWeaver.Test.PairEngine";
    // Sorts BEFORE the engine, as MeshWeaver.AI.OpenAI's row does before MeshWeaver.AI's: a caller
    // that lists by name hands the dependent over first.
    private const string Dependent = "MeshWeaver.Test.PairDependent";
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    private readonly string root = Path.Combine(Path.GetTempPath(), "live-pair-" + Guid.NewGuid().ToString("N"));
    // Written when the mesh is configured — which the base runs from ITS constructor.
    private string? engine1Path;
    private string? dependent1Path;
    private string Engine1 => engine1Path ??= Write(Engine, "g1", EngineSource(1, withLimit: false));
    private string Dependent1 => dependent1Path ??= Write(Dependent, "g1", DependentSource(1, usesLimit: false), Engine1);

    /// <summary>Creates the test over the shared monolith mesh base.</summary>
    public ADependentLandingWithItsDependencyGoesLiveTest(ITestOutputHelper output) : base(output)
    {
    }

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) =>
        base.ConfigureMesh(builder).InstallAssemblies(Engine1, Dependent1);

    private ModuleContexts Contexts => Mesh.ServiceProvider.GetRequiredService<ModuleContexts>();
    private ModuleLiveUpdater Updater => Mesh.ServiceProvider.GetRequiredService<ModuleLiveUpdater>();

    /// <summary>
    /// The engine went live EARLIER and its superseded generation is still in the process (held here, as
    /// a slow reader holds it). The dependent is judged against the generation it will bind: the current one.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task ASupersededGenerationStillLoaded_IsNotWhatTheDependentIsMeasuredAgainst()
    {
        var ct = TestContext.Current.CancellationToken;
        var held = Contexts.Current(Engine)?.Assembly;
        held.Should().NotBeNull("the arrangement: the engine runs in its own context");
        var engine2 = Write(Engine, "g2", EngineSource(2, withLimit: true));
        (await Updater.Swap(engine2, "test: the engine lands").Timeout(Budget).Await(ct))
            .Kind.Should().Be(ModuleSwapKind.Live);
        AppDomain.CurrentDomain.GetAssemblies().Count(a => a.GetName().Name == Engine)
            .Should().BeGreaterThan(1, "the arrangement: both engine generations are in the process");

        var outcome = await Updater.Swap(
                Write(Dependent, "g2", DependentSource(2, usesLimit: true), engine2), "test: the dependent lands")
            .Timeout(Budget).Await(ct);

        outcome.Kind.Should().Be(ModuleSwapKind.Live, outcome.Reason);
        GC.KeepAlive(held);
    }

    /// <summary>
    /// Both land in ONE wave and the caller lists the dependent FIRST. The wave commits the engine
    /// before it, and still answers one outcome per location in the CALLER's order.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task ADependentListedBeforeItsDependency_GoesLiveInTheSameWave()
    {
        var ct = TestContext.Current.CancellationToken;
        var engine2 = Write(Engine, "g2", EngineSource(2, withLimit: true));
        var dependent2 = Write(Dependent, "g2", DependentSource(2, usesLimit: true), engine2);

        var outcomes = await Updater.SwapAll([dependent2, engine2], "test: both land together")
            .Timeout(Budget).Await(ct);

        outcomes.Select(o => o.Module).Should().Equal(Dependent, Engine);
        outcomes.Select(o => o.Kind).Should().OnlyContain(k => k == ModuleSwapKind.Live,
            string.Join(" | ", outcomes.Select(o => o.Reason)));
        (Contexts.Current(Dependent)?.Location).Should().Be(Path.GetFullPath(dependent2));
    }

    /// <summary>
    /// NEGATIVE CONTROL: with the engine NOT updated, the same dependent is still refused, by the missing
    /// type's name, and its running generation keeps serving. The probe judges the current generation; it
    /// was not switched off.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task ADependentWhoseDependencyDidNotLand_IsStillRefusedByName()
    {
        var ct = TestContext.Current.CancellationToken;
        var unlanded = Write(Engine, "not-landed", EngineSource(2, withLimit: true));

        var outcome = await Updater.Swap(
                Write(Dependent, "g2", DependentSource(2, usesLimit: true), unlanded), "test: only the dependent lands")
            .Timeout(Budget).Await(ct);

        outcome.Kind.Should().Be(ModuleSwapKind.Failed);
        outcome.Reason.Should().Contain($"{Engine}.Limit");
        (Contexts.Current(Dependent)?.Location).Should().Be(Path.GetFullPath(Dependent1), "N keeps serving");
    }

    private static string EngineSource(int version, bool withLimit) => $$"""
        [assembly: {{Engine}}.Module]
        namespace {{Engine}};
        public sealed class ModuleAttribute : MeshWeaver.Mesh.MeshNodeProviderAttribute
        {
            public override System.Collections.Generic.IEnumerable<MeshWeaver.Mesh.MeshNode> Nodes =>
                [new MeshWeaver.Mesh.MeshNode("PairEngineProbe") { Name = "v{{version}}", NodeType = "Markdown" }];
        }
        public static class Api { public static string Version => "v{{version}}"; }
        {{(withLimit ? "public static class Limit { public static string Text => \"limited\"; }" : "")}}
        """;

    private static string DependentSource(int version, bool usesLimit) => $$"""
        [assembly: {{Dependent}}.Module]
        namespace {{Dependent}};
        public sealed class ModuleAttribute : MeshWeaver.Mesh.MeshNodeProviderAttribute
        {
            public override System.Collections.Generic.IEnumerable<MeshWeaver.Mesh.MeshNode> Nodes =>
                [new MeshWeaver.Mesh.MeshNode("PairDependentProbe") { Name = "v{{version}} " + {{(usesLimit ? $"{Engine}.Limit.Text" : $"{Engine}.Api.Version")}}, NodeType = "Markdown" }];
        }
        """;

    private string Write(string module, string generation, string source, params string[] references)
    {
        var compilation = CSharpCompilation.Create(module, [CSharpSyntaxTree.ParseText(source)],
            [.. PlatformReferences.Platform(), .. references.Select(r => MetadataReference.CreateFromFile(r))],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var buffer = new MemoryStream();
        var result = compilation.Emit(buffer);
        result.Success.Should().BeTrue(string.Join(Environment.NewLine,
            result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        var directory = Path.Combine(root, "modules", $"{module}@{generation}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, module + ".dll");
        File.WriteAllBytes(path, buffer.ToArray());
        return path;
    }
}
