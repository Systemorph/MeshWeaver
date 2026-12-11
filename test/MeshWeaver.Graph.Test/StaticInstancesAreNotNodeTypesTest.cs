using System;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Markdown;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// 🚨 <b>A STATIC INSTANCE IS NOT A NODETYPE</b> — Systemorph/MeshWeaver#8814.
///
/// <para>Measured on the public instance (2026-12-09): the Create form offered the built-in role
/// <c>Role/Editor</c> and the UI contribution <c>Admin/UiContribution/About</c> as types; a person
/// picked one, the create was ACCEPTED, and the new node's activation logged
/// <i>"path 'Role/Editor' is occupied by a node that is not a NodeType declaration … applying
/// error overlay"</i> at Critical. Two seams let it through, both reading "a static provider serves
/// a node at this path" as "a type is registered at this path":</para>
/// <list type="bullet">
///   <item><c>CreatableTypesProvider</c>'s static bucket offered every static node not opted out
///     of <c>context:create</c> — instances included;</item>
///   <item><c>NodeTypeResolution.Resolve</c> ended the question on any static claim, so the write
///     accepted what activation then refused.</item>
/// </list>
/// <para>The rule both now apply is the activation boundary's: a static node binds as a type when
/// it carries a HubConfiguration; without one it is judged by the same one-sided declaration
/// probe (<c>NodeTypeDeclarationProbe.IsStaticInstance</c>).</para>
/// </summary>
public class StaticInstancesAreNotNodeTypesTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string RoleInstance = "Role/Editor";

    private IMeshService MeshService => Mesh.ServiceProvider.GetRequiredService<IMeshService>();

    /// <summary>The fixture premise: the role really is a STATIC instance on this mesh — otherwise
    /// the facts below would pass for the wrong reason.</summary>
    [Fact(Timeout = 60000)]
    public void ThePremise_RoleEditorIsAStaticInstanceWithNoHubConfiguration()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var node = Mesh.ServiceProvider.FindStaticNode(RoleInstance);
        node.Should().NotBeNull("RoleNodeType serves the built-in roles statically");
        node!.NodeType.Should().Be("Role");
        node.HubConfiguration.Should().BeNull();
        NodeTypeDeclarationProbe.IsStaticInstance(node, Mesh.JsonSerializerOptions).Should().BeTrue();
    }

    /// <summary>
    /// 🚨 The control: every static TYPE registration still passes — the built-in types carry a
    /// HubConfiguration, which is what the activation fast-path binds.
    /// </summary>
    [Fact(Timeout = 60000)]
    public void StaticTypeRegistrations_AreNeverConvictedAsInstances()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        foreach (var type in new[] { "Markdown", "Role", "Group" })
        {
            var node = Mesh.ServiceProvider.FindStaticNode(type);
            node.Should().NotBeNull($"'{type}' is a built-in type");
            NodeTypeDeclarationProbe.IsStaticInstance(node!, Mesh.JsonSerializerOptions)
                .Should().BeFalse($"'{type}' is a type registration, not an instance");
        }
    }

    /// <summary>The write boundary: a static instance's path does not RESOLVE as a NodeType, and
    /// the verdict names what is there.</summary>
    [Fact(Timeout = 60000)]
    public async Task Resolve_AStaticInstancePath_IsOccupiedNotRegistered()
    {
        var verdict = await NodeTypeResolution.Resolve(Mesh, RoleInstance)
            .Should().Within(TestTimeouts.Convergence).Emit("the predicate must reach a verdict",
                cancellationToken: TestContext.Current.CancellationToken);

        verdict.Resolves.Should().BeFalse(
            "activation will refuse an instance of 'Role/Editor' with the error overlay, so the "
            + "write must refuse it first");
        verdict.Occupant.Should().Contain(RoleInstance).And.Contain("Role");
    }

    /// <summary>
    /// 🚨 <b>The positive control — the production write.</b> On the unfixed code this create
    /// SUCCEEDS and the instance activates onto the error overlay.
    /// </summary>
    [Fact(Timeout = 180000)]
    public async Task Create_NamingAStaticInstanceAsItsNodeType_IsRefused()
    {
        var id = "si" + Guid.NewGuid().ToString("N")[..8];
        var failure = await Record.ExceptionAsync(() =>
            MeshService.CreateNode(new MeshNode(id, TestPartition)
                {
                    Name = id,
                    NodeType = RoleInstance,
                    State = MeshNodeState.Active,
                    Content = new MarkdownContent { Content = "# typed as a role instance" },
                })
                .Take(1).Timeout(60.Seconds()).Await(TestContext.Current.CancellationToken));

        failure.Should().NotBeNull(
            "'Role/Editor' is a Role node, not a NodeType declaration — accepting it strands the "
            + "instance on the activation error overlay (#8814)");
        failure!.Message.Should().Contain(RoleInstance);
        Output.WriteLine($"create refused: {failure.Message}");
    }

    /// <summary>
    /// The Create form's source: the static instances the providers serve are not offered as
    /// types, while the built-in types still are.
    /// </summary>
    [Fact(Timeout = 120000)]
    public async Task TheCreateMenu_OffersNoStaticInstance()
    {
        var offered = await Mesh.ServiceProvider.GetRequiredService<ICreatableTypesProvider>()
            .GetCreatableTypes(TestPartition, null)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
        var paths = offered.Select(t => t.NodeTypePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Output.WriteLine("offered: " + string.Join(", ", paths.Order()));

        paths.Should().NotContain(RoleInstance,
            "a Role node is not a type — picking it is how the production instance was stranded");
        var instances = Mesh.ServiceProvider.EnumerateStaticNodes()
            .Where(n => NodeTypeDeclarationProbe.IsStaticInstance(n, Mesh.JsonSerializerOptions))
            .Select(n => n.Path)
            .Where(paths.Contains)
            .ToArray();
        instances.Should().BeEmpty("no static instance may be offered as a type");
        paths.Should().Contain("Markdown", "the built-in types are still offered");
    }
}
