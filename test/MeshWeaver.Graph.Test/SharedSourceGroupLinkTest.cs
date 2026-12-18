using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MeshWeaver.Compiler;
using MeshWeaver.Application.Styles;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Layout;
using MeshWeaver.Mesh;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// #9458 — a NodeType whose Sources carry a <c>shared=@X/Source</c> entry shows a "shared" group in
/// its side menu. Its heading was a bare toggle, so a reader clicking it to reach the shared source
/// got nowhere. The heading of a group whose root lies OUTSIDE the type now links to that root; the
/// type's own folders stay plain toggles.
/// </summary>
public class SharedSourceGroupLinkTest
{
    private const string TypePath = "Acme/Timesheet";

    private static readonly string[] Sources = ["namespace:Source scope:subtree", "shared=@Acme/Source"];

    private static IReadOnlyList<CodeQueryGroup> Groups() =>
        CodeQueryResolver.GroupAll(Sources, CodeQueryResolver.DefaultSources, TypePath,
            CodeQueryResolver.DefaultSourceGroupName);

    private static MeshNode Code(string path)
    {
        var i = path.LastIndexOf('/');
        return new MeshNode(path[(i + 1)..], path[..i]) { NodeType = CodeNodeType.NodeType, Name = path[(i + 1)..] };
    }

    [Fact]
    public void SharedGroup_LinksToItsSharedSource()
    {
        var shared = Groups().Single(g => g.Name == "shared");
        Assert.Equal("/Acme/Source", NodeTypeLayoutAreas.SharedGroupHref(shared, TypePath));
    }

    [Fact]
    public void OwnSourceGroup_StaysAToggle()
    {
        var own = Groups().Single(g => g.Name == CodeQueryResolver.DefaultSourceGroupName);
        Assert.Null(NodeTypeLayoutAreas.SharedGroupHref(own, TypePath));
    }

    /// <summary>Mesh paths compare case-insensitively: the type's own subtree in other casing is still its own.</summary>
    [Fact]
    public void OwnGroupInOtherCasing_StaysAToggle()
    {
        var own = new CodeQueryGroup("src", [], [], "acme/timesheet/Source");
        Assert.Null(NodeTypeLayoutAreas.SharedGroupHref(own, TypePath));
    }

    [Fact]
    public void GroupWithoutASingleRoot_HasNoLink()
    {
        var mixed = new CodeQueryGroup("mixed", [], [], null);
        Assert.Null(NodeTypeLayoutAreas.SharedGroupHref(mixed, TypePath));
    }

    [Fact]
    public void SideMenu_SharedHeading_CarriesTheLink()
    {
        var groups = Groups();
        var resolved = groups.Select(g => (g, (IReadOnlyList<MeshNode>)(g.Name == "shared"
                ? [Code("Acme/Source/Common.cs")]
                : [Code($"{TypePath}/Source/Timesheet.cs")])))
            .ToList();

        var root = NodeTypeLayoutAreas.BuildCodeNavGroup("Sources", FluentIcons.Code(), TypePath, resolved, TypePath);

        var subGroups = SubGroups(root);
        Assert.Equal("/Acme/Source", subGroups.Single(g => Equals(g.Title, "shared")).Skin.Url);
        Assert.Null(subGroups.Single(g => Equals(g.Title, CodeQueryResolver.DefaultSourceGroupName)).Skin.Url);
    }

    /// <summary>The nested groups of a container — its views, which the control keeps non-public.
    /// Reflection because <c>NavGroupControl.Views</c> has no public accessor; switch to it once one
    /// exists (a rename then fails here at run time, which the NotNull names).</summary>
    private static List<NavGroupControl> SubGroups(NavGroupControl group)
    {
        var property = typeof(NavGroupControl).GetProperty("Views", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(property);
        var views = Assert.IsAssignableFrom<IEnumerable<object?>>(property.GetValue(group));
        return views.OfType<NavGroupControl>().ToList();
    }
}
