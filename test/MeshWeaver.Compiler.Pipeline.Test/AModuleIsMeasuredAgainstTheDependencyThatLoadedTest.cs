using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static MeshWeaver.Graph.Test.AModuleWhoseDependencyIsAbsentIsWithdrawnAtBootTest;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// 🚨 <b>A dependent is measured against the copy of its dependency that LOADED, never against the
/// newer one boot refused (MeshWeaver#10217).</b> Each module falls back on its own: a base whose
/// newest generation does not link here runs its previous one, or the image's. The link probe kept
/// reading the refused generation's file, so a dependent calling a member only that generation has
/// passed it, and died with <see cref="MissingMethodException"/> at the first call: one closure, two
/// halves, nothing said. The dependent now falls back as well, or is refused by name.
/// </summary>
public sealed class AModuleIsMeasuredAgainstTheDependencyThatLoadedTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Absent = "MeshWeaver.Test.LoadedNotDeployed";
    private const string Base = "MeshWeaver.Test.LoadedBase";
    private const string NeedsNew = "MeshWeaver.Test.LoadedNeedsNew";
    private const string HasPrevious = "MeshWeaver.Test.LoadedHasPrevious";
    private const string NeedsOld = "MeshWeaver.Test.LoadedNeedsOld";

    private readonly string root = Path.Combine(Path.GetTempPath(), "boot-loaded-" + Guid.NewGuid().ToString("N"));

    private static byte[] BaseModule(string extra, params MetadataReference[] references) => Compile(Base, $$"""
        namespace {{Base}};
        public static class Chat
        {
            {{extra}}
            public static MeshWeaver.Messaging.MessageHubConfiguration Old(
                MeshWeaver.Messaging.MessageHubConfiguration configuration) => configuration;
        }
        """, references);

    private static byte[] Dependent(string name, string member, string basePath) => Compile(name, $$"""
        [assembly: {{name}}.Module]
        namespace {{name}};
        public static class Own
        {
            public static MeshWeaver.Messaging.MessageHubConfiguration Configure(
                MeshWeaver.Messaging.MessageHubConfiguration configuration) => {{Base}}.Chat.{{member}}(configuration);
        }
        public sealed class ModuleAttribute : MeshWeaver.Mesh.MeshNodeProviderAttribute
        {
            public override System.Collections.Generic.IEnumerable<System.Func<
                MeshWeaver.Messaging.MessageHubConfiguration, MeshWeaver.Messaging.MessageHubConfiguration>> HubConfigurations =>
                [Own.Configure];
        }
        """, [MetadataReference.CreateFromFile(basePath)]);

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
    {
        // Never written to disk: the deployment does not carry it, so the base's newest generation cannot link.
        var absent = MetadataReference.CreateFromImage(Compile(Absent, $"namespace {Absent}; public sealed class Missing;", []));
        var runs = Write(root, Base, "g1", BaseModule(""));
        var refused = Write(root, Base, "g2", BaseModule($$"""
            public static {{Absent}}.Missing? Unused;
            public static MeshWeaver.Messaging.MessageHubConfiguration New(
                MeshWeaver.Messaging.MessageHubConfiguration configuration) => configuration;
            """, absent));

        var needsNew = Write(root, NeedsNew, "g2", Dependent(NeedsNew, "New", refused));
        var previous = Write(root, HasPrevious, "g1", Dependent(HasPrevious, "Old", runs));
        var hasPrevious = Write(root, HasPrevious, "g2", Dependent(HasPrevious, "New", refused));
        var needsOld = Write(root, NeedsOld, "g2", Dependent(NeedsOld, "Old", refused));

        return base.ConfigureMesh(builder).InstallModules(
        [
            new ModuleInstallCandidate(needsNew),
            new ModuleInstallCandidate(hasPrevious) { Previous = () => previous },
            new ModuleInstallCandidate(needsOld),
            new ModuleInstallCandidate(refused) { Previous = () => runs },
        ]);
    }

    /// <summary>The mesh boots with one consistent closure, and every module that could not follow is named.</summary>
    [Fact]
    public void ADependentOfARefusedGeneration_FallsBackWithIt_OrIsRefusedNamingTheMember()
    {
        var refused = Mesh.ServiceProvider.GetServices<IncompatibleModule>().ToArray();
        var fallbacks = Mesh.ServiceProvider.GetServices<FallbackModule>().ToArray();
        var contexts = Mesh.ServiceProvider.GetRequiredService<ModuleContexts>();

        // Positive control: the base runs its previous generation because the newest does not link here.
        fallbacks.Should().Contain(m => m.Name == Base && m.PreviousGeneration == Base + "@g1");

        var dependent = refused.Should().ContainSingle(m => m.Name == NeedsNew,
            "it calls a member the generation that loaded does not have").Subject;
        dependent.Error.Should().Contain("Chat").And.Contain("New");
        dependent.RefusedBeforeLoad.Should().BeTrue();
        contexts.Current(NeedsNew).Should().BeNull();

        fallbacks.Should().Contain(m => m.Name == HasPrevious && m.PreviousGeneration == HasPrevious + "@g1",
            "its previous generation fits the base that loaded, so both halves fall back together");

        // Negative control: a dependent the running base satisfies keeps its newest generation.
        refused.Should().NotContain(m => m.Name == NeedsOld);
        fallbacks.Should().NotContain(m => m.Name == NeedsOld);
        contexts.Current(NeedsOld).Should().NotBeNull();
    }
}
