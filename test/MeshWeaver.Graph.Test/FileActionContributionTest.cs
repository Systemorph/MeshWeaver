using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using MeshWeaver.ContentCollections;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// The FILE contribution lane (<see cref="UiContribution.FileContext"/>, <c>Doc/GUI/FileActions</c>): a
/// package offers an action on content files of the kinds it handles — an image editor's "Edit picture"
/// — through data. Every gate only narrows: the extension, the holding node's permissions, admin-only,
/// the contributor's own partition, and the live read of the package the action leads to.
/// </summary>
public class FileActionContributionTest
{
    private static (MeshNode, UiContribution) C(string path, UiContribution content) => (MeshNode.FromPath(path), content);

    private static readonly ImmutableList<string> Pictures = [".jpg", ".jpeg", ".png", ".webp"];

    private static UiContribution EditPicture => new()
    {
        Context = UiContribution.FileContext,
        Label = "Edit picture",
        Href = "/ImageEditor/Home/Open/{file}",
        Address = "ImageEditor",
        RequiredPermission = Permission.Update,
        Gates = new UiContributionGates { FileExtensions = Pictures, RequireAddressAccess = true },
    };

    [Fact]
    public void AnAction_IsOfferedOnTheFilesItHandles_WithTheFileReferenceEscapedIntoItsHref()
    {
        var actions = UiContributionProjection.ProjectFileActions(
            [C("ImageEditor/FileActions/EditPicture", EditPicture)],
            "Acme/Team", "content", "photos/Summer Day.JPG", isAdmin: false, viewerId: "jroe");

        var action = actions.Should().ContainSingle().Subject;
        action.Href.Should().Be("/ImageEditor/Home/Open/" + Uri.EscapeDataString("Acme/Team/content/photos/Summer Day.JPG"),
            "{file} is the reference {node}/{collection}/{path}, escaped into ONE path segment; the extension gate ignores case");
        action.RequiredPermission.Should().Be(Permission.Update);
        action.AccessAddress.Should().Be("ImageEditor", "the action shows only once the viewer can read the package it leads to");

        UiContributionProjection.ProjectFileActions([C("ImageEditor/FileActions/EditPicture", EditPicture)],
                "Acme/Team", "content", "report.pdf", isAdmin: false, viewerId: "jroe")
            .Should().BeEmpty("a picture editor is not offered on a PDF");
    }

    [Fact]
    public void EveryGate_OnlyNarrows()
    {
        var contributions = new[]
        {
            C("ImageEditor/FileActions/Edit", EditPicture),
            C("ImageEditor/FileActions/Admin", EditPicture with { Href = "/ImageEditor/Admin/{file}", Gates = new UiContributionGates { AdminOnly = true } }),
            C("Other/FileActions/Foreign", EditPicture with { Href = "/Other/{file}", Address = "ImageEditor" }),
            C("Other/FileActions/External", EditPicture with { Href = "https://example.com/{file}", Address = null, Gates = null }),
            C("Other/FileActions/NoHref", EditPicture with { Href = null, Address = null, Gates = null }),
            C("Other/FileActions/Shape", EditPicture with { Href = "/Other/{file}", Address = null, Gates = new UiContributionGates { NodeTypes = ["Space"] } }),
            C("Other/FileActions/NoAddress", EditPicture with { Href = "/Other/{file}", Address = null }),
            C("Other/Menu/X", new UiContribution { Context = UiContribution.NodeContext, Area = "X", Href = "/x" }),
        };

        UiContributionProjection.ProjectFileActions(contributions, "Acme", "content", "a.png", isAdmin: false, viewerId: "jroe")
            .Select(a => a.Href).Should().Equal(["/ImageEditor/Home/Open/" + Uri.EscapeDataString("Acme/content/a.png")],
                "admin-only for a non-admin, an address outside the contributor's partition, an external href, a missing href, a "
                + "gate on the holding node's shape (never read here), an address probe with nothing to probe and another context are all dropped");
        UiContributionProjection.ProjectFileActions(contributions, "Acme", "content", "a.png", isAdmin: true, viewerId: "jroe")
            .Should().HaveCount(2, "an admin also gets the admin-only action");
    }

    [Fact]
    public void TheHoldingNodesPermissions_DecideTheRest()
    {
        var projected = UiContributionProjection.ProjectFileActions(
            [
                C("ImageEditor/FileActions/Edit", EditPicture),
                C("Viewer/FileActions/Look", new UiContribution { Context = UiContribution.FileContext, Href = "/Viewer/{file}", Label = "Look" }),
            ],
            "Acme", "content", "a.webp", isAdmin: false, viewerId: "jroe");

        UiContributionProjection.FilterFileActions(projected, Permission.Read).Select(a => a.Label).Should().Equal(["Look"],
            "editing needs Update on the node that holds the picture; an action declaring nothing still needs Read");
        UiContributionProjection.FilterFileActions(projected, Permission.Read | Permission.Update).Should().HaveCount(2);
        UiContributionProjection.FilterFileActions(projected, Permission.Update).Should().BeEmpty("never less than Read");
    }

    [Fact]
    public void TheAddressProbe_HidesTheActionUntilTheViewerCanReadThePackage()
    {
        var projected = UiContributionProjection.ProjectFileActions(
            [C("ImageEditor/FileActions/Edit", EditPicture)], "Acme", "content", "a.png", isAdmin: false, viewerId: "jroe");
        var verdict = new Subject<PermissionCheckOutcome>();
        var undetermined = new List<string>();
        var seen = new List<int>();
        using var _ = UiContributionFileActions.WithAddressAccess(projected, _ => verdict, (address, _) => undetermined.Add(address))
            .Subscribe(list => seen.Add(list.Count));

        seen.Should().Equal([0], "a pending probe hides the action rather than holding the page");
        verdict.OnNext(PermissionCheckOutcome.FromVerdict(true));
        seen.Should().Equal([0, 1], "acquiring the package shows it, live");
        verdict.OnNext(PermissionCheckOutcome.FromVerdict(false));
        seen.Should().Equal([0, 1, 0], "a revoked grant hides it again");
        undetermined.Should().BeEmpty();
    }

    [Fact]
    public void TheSeedValidator_KnowsTheFileLane()
    {
        static MeshNode Seed(string id, UiContribution content) =>
            new(id, "ImageEditor/FileActions") { Name = id, NodeType = UiContributionNodeType.NodeType, Content = content };

        UiContributionSeedValidation.Validate([Seed("Edit", EditPicture with { LabelKey = "imageEditor.edit" })])
            .Should().BeEmpty("a File action needs no Area, and RequireAddressAccess is folded on this lane");
        UiContributionSeedValidation.Validate([Seed("NoHref", EditPicture with { Href = null, LabelKey = "k" })])
            .Should().ContainSingle(p => p.Contains("without an Href"));
        UiContributionSeedValidation.Validate([Seed("Foreign", EditPicture with { Address = "Other", LabelKey = "k" })])
            .Should().ContainSingle(p => p.Contains("outside the contribution's own partition"));
        UiContributionSeedValidation.Validate([Seed("Menu", new UiContribution
            {
                Context = UiContribution.NodeContext, Area = "X",
                Gates = new UiContributionGates { FileExtensions = [".png"] },
            })])
            .Should().ContainSingle(p => p.Contains("FileExtensions"), "the extension gate is inert anywhere but the File lane");
        UiContributionSeedValidation.PlatformContexts.Should().Contain(UiContribution.FileContext);
    }

    [Theory]
    [InlineData("content:picture/3f2a.png", "picture/3f2a.png")]
    [InlineData("content/me.jpg", "me.jpg")]
    [InlineData("Content:me.jpg", "me.jpg")]
    [InlineData("content:", null)]
    [InlineData("🙂", null)]
    [InlineData("https://example.com/a.png", null)]
    [InlineData("Person", null)]
    [InlineData(null, null)]
    public void APictureIcon_NamesTheFileInTheNodesContentCollection(string? icon, string? file)
        => MeshNodeImageHelper.ContentFileOf(icon).Should().Be(file);

    [Fact]
    public void TheRow_IsAButtonPerAction_AndNothingWithoutOne()
    {
        FileActionControls.Row([]).Should().BeNull("a file without actions shows no empty row");
        FileActionControls.Row([new FileAction("a", "Edit picture", null, "/ImageEditor/Home/Open/x")])
            .Should().BeOfType<MeshWeaver.Layout.StackControl>();
    }
}
