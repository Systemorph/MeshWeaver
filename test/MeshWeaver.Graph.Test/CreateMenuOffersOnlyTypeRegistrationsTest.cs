using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// <b>THE CREATE MENU OFFERS ONLY WHAT ACTIVATION CAN BIND AS A TYPE</b> - Systemorph/MeshWeaver#8814.
///
/// <para><b>Measured in production</b> (memex-cloud, 2026-12-09T19:11:14Z): the Create form logged
/// <c>Creating node at {user}/ImageEditor/Test1 with type Admin/UiContribution/About</c> and
/// <c>Successfully created node</c>; the instance's activation then logged <c>path
/// 'Admin/UiContribution/About' is occupied by a node that is not a NodeType declaration</c>.
/// <c>Admin/UiContribution/About</c> is a seeded <c>UiContribution</c> INSTANCE. The type picker
/// offered it because <c>CreatableTypesProvider.BuildInfos</c> step 2 admits every static node that
/// has not opted out of <c>context:create</c>, instances included.</para>
///
/// <para>The fixture registers both shapes side by side: <see cref="SeedPath"/> has the About seed's
/// shape (NodeType <c>UiContribution</c>, <see cref="UiContribution"/> content, no HubConfiguration)
/// and <see cref="RegistrationPath"/> is a genuine type registration (a HubConfiguration and no
/// NodeType stamp - the Markdown / Group / Role shape).</para>
/// </summary>
public class CreateMenuOffersOnlyTypeRegistrationsTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string SeedNamespace = "Probe8814/UiContribution";
    private const string SeedPath = SeedNamespace + "/About";
    private const string RegistrationPath = "Probe8814Type";

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .AddMeshNodes(
                new MeshNode("About", SeedNamespace)
                {
                    Name = "About",
                    NodeType = UiContributionNodeType.NodeType,
                    Content = new UiContribution
                    {
                        Context = UiContribution.SettingsContext,
                        Area = "Probe8814Settings",
                        Label = "About",
                    },
                },
                new MeshNode(RegistrationPath)
                {
                    Name = "Probe 8814 type",
                    HubConfiguration = config => config,
                });

    /// <summary>
    /// THE REPRODUCTION. The first assertion is the control: the type registration is offered. The
    /// second is the defect: on main the seeded instance is offered too, and the form then submits it
    /// as a NodeType that activation refuses.
    /// </summary>
    [Fact(Timeout = 240000)] // literal: an attribute argument must be a constant.
    public async Task TheRootCreateMenu_OffersTheTypeRegistration_AndNotTheSeededInstance()
    {
        var ct = TestContext.Current.CancellationToken;
        var offered = await RootMenu(ct);
        Output.WriteLine($"root Create menu offers {offered.Count}: {string.Join(", ", offered.OrderBy(x => x))}");

        offered.Should().Contain(RegistrationPath,
            "a static registration with a HubConfiguration and no NodeType stamp is how a platform type is "
            + "declared, and activation binds it on its static fast path");
        offered.Should().NotContain(SeedPath,
            "the seed is an INSTANCE (NodeType UiContribution, UiContribution content, no HubConfiguration) - "
            + "a node created with it as its type is refused at activation as 'occupied by a node that is not "
            + "a NodeType declaration' (#8814), so the Create menu must not offer it");
    }

    /// <summary>
    /// The boundary, read off this mesh's REAL static registrations: which of them activation would
    /// refuse as a type - no HubConfiguration (so no static fast path) AND provably not a declaration
    /// (NodeType set and not <c>NodeType</c>, content not a <see cref="NodeTypeDefinition"/>, the rule
    /// of <c>NodeTypeDeclarationProbe.IsProvablyNotADeclaration</c>). Every candidate is printed with
    /// its shape, so the set a menu filter on that rule removes is on record; the assertions are the
    /// cases whose answer is known.
    /// </summary>
    [Fact]
    public void NoPlatformTypeRegistrationIsRefusedAsAType()
    {
        var config = Mesh.ServiceProvider.GetRequiredService<MeshConfiguration>();
        var candidates = Mesh.ServiceProvider.EnumerateStaticNodes()
            .Where(n => !config.IsExcludedFromContext(n.NodeType, MeshContexts.Create)
                        && !n.IsExcludedFromContext(MeshContexts.Create))
            .OrderBy(n => n.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var refused = candidates.Where(ActivationRefusesAsAType)
            .Select(n => n.Path)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var n in candidates)
            Output.WriteLine($"{(refused.Contains(n.Path) ? "REFUSED" : "type")} {n.Path} "
                + $"nodeType='{n.NodeType}' hubConfiguration={(n.HubConfiguration is not null)}");

        refused.Should().Contain(SeedPath, "the fixture's seed has the About seed's shape");
        refused.Should().NotContain(RegistrationPath, "a HubConfiguration is activation's static fast path");
        string[] platformTypes =
            ["Markdown", "Group", "Role", "Redirect", "UiContribution", "HomeTab", "License", "WhatsNew"];
        Output.WriteLine("named platform types among the candidates: " + string.Join(", ", platformTypes
            .Where(p => candidates.Any(n => string.Equals(n.Path, p, StringComparison.OrdinalIgnoreCase)))));
        platformTypes.Where(refused.Contains).OrderBy(x => x).Should().BeEmpty(
            "these are platform TYPE registrations a person creates from the menu; a rule that removed one "
            + "would shrink the menu, which is #4040 again");
    }

    private bool ActivationRefusesAsAType(MeshNode node) =>
        node.HubConfiguration is null
        && !string.IsNullOrEmpty(node.NodeType)
        && !string.Equals(node.NodeType, MeshNode.NodeTypePath, StringComparison.OrdinalIgnoreCase)
        && node.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions) is null;

    private async Task<HashSet<string>> RootMenu(CancellationToken ct)
    {
        var types = await Mesh.ServiceProvider.GetRequiredService<ICreatableTypesProvider>()
            .GetCreatableTypes(null, null)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        return types.Select(t => t.NodeTypePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
