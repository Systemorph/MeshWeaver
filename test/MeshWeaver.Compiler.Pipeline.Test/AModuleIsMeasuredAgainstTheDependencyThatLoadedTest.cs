using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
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

    internal static byte[] BaseModule(string name, string extra, params MetadataReference[] references) => Compile(name, $$"""
        namespace {{name}};
        public static class Chat
        {
            {{extra}}
            public static MeshWeaver.Messaging.MessageHubConfiguration Old(
                MeshWeaver.Messaging.MessageHubConfiguration configuration) => configuration;
        }
        """, references);

    internal static byte[] Dependent(string name, string baseName, string member, string basePath) => Compile(name, $$"""
        [assembly: {{name}}.Module]
        namespace {{name}};
        public static class Own
        {
            public static MeshWeaver.Messaging.MessageHubConfiguration Configure(
                MeshWeaver.Messaging.MessageHubConfiguration configuration) => {{baseName}}.Chat.{{member}}(configuration);
        }
        public sealed class ModuleAttribute : MeshWeaver.Mesh.MeshNodeProviderAttribute
        {
            public override System.Collections.Generic.IEnumerable<System.Func<
                MeshWeaver.Messaging.MessageHubConfiguration, MeshWeaver.Messaging.MessageHubConfiguration>> HubConfigurations =>
                [Own.Configure];
        }
        """, [MetadataReference.CreateFromFile(basePath)]);

    /// <summary>The members the module at <paramref name="path"/> calls on a base's <c>Chat</c> type.</summary>
    internal static string[] CalledOnChat(string path)
    {
        using var file = new PEReader(File.OpenRead(path));
        var reader = file.GetMetadataReader();
        return
        [
            .. reader.MemberReferences.Select(reader.GetMemberReference)
                .Where(m => m.Parent.Kind == HandleKind.TypeReference
                    && reader.GetString(reader.GetTypeReference((TypeReferenceHandle)m.Parent).Name) == "Chat")
                .Select(m => reader.GetString(m.Name)),
        ];
    }

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
    {
        // Never written to disk: the deployment does not carry it, so the base's newest generation cannot link.
        var absent = MetadataReference.CreateFromImage(Compile(Absent, $"namespace {Absent}; public sealed class Missing;", []));
        var runs = Write(root, Base, "g1", BaseModule(Base, ""));
        var refused = Write(root, Base, "g2", BaseModule(Base, $$"""
            public static {{Absent}}.Missing? Unused;
            public static MeshWeaver.Messaging.MessageHubConfiguration New(
                MeshWeaver.Messaging.MessageHubConfiguration configuration) => configuration;
            """, absent));

        var needsNew = Write(root, NeedsNew, "g2", Dependent(NeedsNew, Base, "New", refused));
        var previous = Write(root, HasPrevious, "g1", Dependent(HasPrevious, Base, "Old", runs));
        var hasPrevious = Write(root, HasPrevious, "g2", Dependent(HasPrevious, Base, "New", refused));
        var needsOld = Write(root, NeedsOld, "g2", Dependent(NeedsOld, Base, "Old", refused));

        // The wiring every assertion below rests on: which member each file calls on the base.
        CalledOnChat(needsNew).Should().Equal("New");
        CalledOnChat(hasPrevious).Should().Equal("New");
        CalledOnChat(previous).Should().Equal("Old");
        CalledOnChat(needsOld).Should().Equal("Old");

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

/// <summary>
/// The same rule when the IMAGE's copy is what runs, with a second copy to be confused by: an earlier
/// batch's generation of the base, which has the member, is still in the process after the image copy
/// replaced it. The dependent is measured against the image copy that is running (MeshWeaver#10247).
/// </summary>
public sealed class AModuleIsMeasuredAgainstTheImageCopyThatLoadedTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Absent = "MeshWeaver.Test.ImageNotDeployed";
    private const string Base = "MeshWeaver.Test.ImageBase";
    private const string NeedsNew = "MeshWeaver.Test.ImageNeedsNew";
    private const string NeedsOld = "MeshWeaver.Test.ImageNeedsOld";

    private const string New = """
        public static MeshWeaver.Messaging.MessageHubConfiguration New(
            MeshWeaver.Messaging.MessageHubConfiguration configuration) => configuration;
        """;

    private readonly string root = Path.Combine(Path.GetTempPath(), "boot-image-" + Guid.NewGuid().ToString("N"));
    private string image = "";

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
    {
        var absent = MetadataReference.CreateFromImage(Compile(Absent, $"namespace {Absent}; public sealed class Missing;", []));
        var earlier = Write(root, Base, "g0", AModuleIsMeasuredAgainstTheDependencyThatLoadedTest.BaseModule(Base, New));
        image = Write(root, Base, "image", AModuleIsMeasuredAgainstTheDependencyThatLoadedTest.BaseModule(Base, ""));
        var refused = Write(root, Base, "g2", AModuleIsMeasuredAgainstTheDependencyThatLoadedTest.BaseModule(
            Base, $"public static {Absent}.Missing? Unused; {New}", absent));
        var needsNew = Write(root, NeedsNew, "g1",
            AModuleIsMeasuredAgainstTheDependencyThatLoadedTest.Dependent(NeedsNew, Base, "New", refused));
        var needsOld = Write(root, NeedsOld, "g1",
            AModuleIsMeasuredAgainstTheDependencyThatLoadedTest.Dependent(NeedsOld, Base, "Old", refused));
        AModuleIsMeasuredAgainstTheDependencyThatLoadedTest.CalledOnChat(needsNew).Should().Equal("New");
        AModuleIsMeasuredAgainstTheDependencyThatLoadedTest.CalledOnChat(needsOld).Should().Equal("Old");

        return base.ConfigureMesh(builder).InstallAssemblies(earlier).InstallModules(
        [
            new ModuleInstallCandidate(needsNew),
            new ModuleInstallCandidate(needsOld),
            new ModuleInstallCandidate(refused) { ImageBaseline = image },
        ]);
    }

    /// <summary>The image copy runs, the dependent it cannot serve is refused, the other one is kept.</summary>
    [Fact]
    public void ADependentTheImageCopyCannotServe_IsRefused_ThoughAnotherCopyInTheProcessCould()
    {
        var refused = Mesh.ServiceProvider.GetServices<IncompatibleModule>().ToArray();
        var contexts = Mesh.ServiceProvider.GetRequiredService<ModuleContexts>();

        // Positive control: the image copy is the one that runs.
        Mesh.ServiceProvider.GetServices<FallbackModule>().Should().Contain(m => m.Name == Base && m.RunsImageBaseline);
        (contexts.Current(Base)?.Assembly.Location).Should().Be(image);

        refused.Should().ContainSingle(m => m.Name == NeedsNew).Subject.Error.Should().Contain("New");
        contexts.Current(NeedsNew).Should().BeNull();
        refused.Should().NotContain(m => m.Name == NeedsOld);
        contexts.Current(NeedsOld).Should().NotBeNull();
    }
}
