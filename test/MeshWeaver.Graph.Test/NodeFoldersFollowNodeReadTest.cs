using System;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.AI;
using MeshWeaver.ContentCollections;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// 🚨 MeshWeaver#9602: a content collection's folders can be named after DESCENDANT NODES — a Space's
/// collection holds a child's files under <c>{child}/…</c> — and every listing of it was decided on
/// Read of the collection's OWNER alone. A viewer who may read the space but not one child saw that
/// child's name as a folder, and could fetch the files in it through the owner's collection URL,
/// while opening the child itself answered not-found.
///
/// <para>The fixture: a space with a FileSystem collection holding three folders — <c>Open</c> and
/// <c>Secret</c>, each named after a child node, and <c>images</c>, which names no node. A policy at
/// <c>Secret</c> breaks inheritance, so the space's Viewer grant does not reach it. The reader holds
/// that space grant only; the insider holds it AND a grant at <c>Secret</c> — the negative control,
/// which must still see everything.</para>
/// </summary>
public class NodeFoldersFollowNodeReadTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string SpaceType = "NodeFolderSpace";
    private const string Space = "NodeFolders";
    private const string Reader = "node-folder-reader";
    private const string Insider = "node-folder-insider";
    private const string SpaceEditor = "node-folder-space-editor";
    // Admin (so Delete + Create) on the space, and only Viewer on Secret — so a refusal on Secret is the
    // folder rule (no Update on Secret), not a missing Read (which would answer as absent instead).
    private const string SpaceAdmin = "node-folder-space-admin";
    // Admin on the space and nothing at Secret: Secret is unreadable to it, so a delete there answers as absent.
    private const string BlindAdmin = "node-folder-blind-admin";

    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "Files", "NodeFolders", Guid.NewGuid().ToString("N"));

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
    {
        foreach (var (folder, file) in new[] { ("Open", "a.txt"), ("Secret", "b.txt"), ("images", "c.txt") })
        {
            Directory.CreateDirectory(Path.Combine(_root, folder));
            File.WriteAllText(Path.Combine(_root, folder, file), $"{folder} bytes");
        }

        return ConfigureMeshBase(builder)
            .AddMeshNodes(
                new MeshNode(SpaceType)
                {
                    Name = "Node Folder Space",
                    // Editable, so the upload half of the rule (a folder that names a node needs Update
                    // on that node) can be exercised on the same tree.
                    HubConfiguration = config => config.AddContentCollection(_ => new ContentCollectionConfig
                    {
                        Name = ContentCollectionsExtensions.DefaultCollectionName,
                        SourceType = "FileSystem",
                        BasePath = _root,
                        IsEditable = true,
                        ExposeInChildren = true,
                    }),
                },
                new MeshNode(Space) { Name = Space, NodeType = SpaceType },
                new MeshNode("Open", Space) { Name = "Open", NodeType = "Markdown" },
                new MeshNode("Secret", Space) { Name = "Secret", NodeType = "Markdown" },
                AssignmentNodeFactory.Policy($"{Space}/Secret", new PartitionAccessPolicy { BreaksInheritance = true }),
                AssignmentNodeFactory.UserRole(Reader, Role.Viewer.Id, Space),
                AssignmentNodeFactory.UserRole(Insider, Role.Viewer.Id, Space),
                AssignmentNodeFactory.UserRole(Insider, Role.Viewer.Id, $"{Space}/Secret"),
                AssignmentNodeFactory.UserRole(SpaceEditor, Role.Editor.Id, Space),
                AssignmentNodeFactory.UserRole(SpaceAdmin, Role.Admin.Id, Space),
                AssignmentNodeFactory.UserRole(SpaceAdmin, Role.Viewer.Id, $"{Space}/Secret"),
                AssignmentNodeFactory.UserRole(BlindAdmin, Role.Admin.Id, Space));
    }

    private static AccessContext As(string user) => new() { ObjectId = user, Name = user };

    private AccessService Access => Mesh.ServiceProvider.GetRequiredService<AccessService>();

    /// <summary>The fixture says what it claims: the reader reads the space and Open, not Secret; the insider reads all three.</summary>
    [Fact(Timeout = 60_000)]
    public async Task Precondition_TheGrantsAreWhatTheTestAssumes()
    {
        var ct = TestContext.Current.CancellationToken;
        (await Read($"{Space}", Reader)).Should().BeTrue("the reader holds Viewer on the space");
        (await Read($"{Space}/Open", Reader)).Should().BeTrue("Open inherits the space grant");
        (await Read($"{Space}/Secret", Reader)).Should().BeFalse("the policy at Secret breaks inheritance");
        (await Read($"{Space}/Secret", Insider)).Should().BeTrue("the insider holds a grant at Secret itself");

        async Task<bool> Read(string path, string user) =>
            (await Mesh.GetEffectivePermissions(path, user).Take(1).Timeout(TestTimeouts.Convergence).Await(ct))
                .HasFlag(Permission.Read);
    }

    /// <summary>The listing (MCP/REST <c>ContentList</c>) does not name the node the reader cannot read.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ContentList_HidesTheFolderOfAnUnreadableNode()
    {
        var names = await ListAs(Reader, $"{Space}/content", TestContext.Current.CancellationToken);
        names.Should().Contain(["Open", "images"], "readable nodes and plain folders are listed");
        names.Should().NotContain("Secret", "a folder named after a node the reader cannot read is that node's name");
    }

    /// <summary>NEGATIVE CONTROL: a viewer with Read on the node still sees its folder.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ContentList_StillListsTheFolder_ForAViewerWhoMayReadTheNode()
    {
        var names = await ListAs(Insider, $"{Space}/content", TestContext.Current.CancellationToken);
        names.Should().Contain(["Open", "Secret", "images"]);
    }

    /// <summary>Listing INSIDE the hidden folder answers like an absent folder.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ContentList_InsideTheHiddenFolder_AnswersAsAbsent()
    {
        string answer;
        using (Access.SwitchAccessContext(As(Reader)))
            answer = await new MeshOperations(Mesh).ContentList($"{Space}/content/Secret")
                .Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
        answer.Should().StartWith("Error: Folder not found", "the folder is that node, which the reader cannot read");
        answer.Should().NotContain("b.txt");
    }

    /// <summary>The file route does not serve an unreadable node's file through its owner's collection.</summary>
    [Fact(Timeout = 120_000)]
    public async Task FileResolution_ThroughTheOwnersCollection_IsNotFound_ForTheReader()
    {
        var ct = TestContext.Current.CancellationToken;
        var denied = await ContentFileResolver.Resolve(Mesh, $"{Space}/content/Secret/b.txt", As(Reader))
            .Timeout(TestTimeouts.Convergence).Await(ct);
        denied.Resolution.Should().BeNull("the reader cannot read Secret, so its file is not there for them");

        var open = await ContentFileResolver.Resolve(Mesh, $"{Space}/content/Open/a.txt", As(Reader))
            .Timeout(TestTimeouts.Convergence).Await(ct);
        open.Resolution.Should().NotBeNull("a readable node's file still resolves");

        var plain = await ContentFileResolver.Resolve(Mesh, $"{Space}/content/images/c.txt", As(Reader))
            .Timeout(TestTimeouts.Convergence).Await(ct);
        plain.Resolution.Should().NotBeNull("a folder that names no node is the owner's, as before");
    }

    /// <summary>NEGATIVE CONTROL: the insider still resolves the file.</summary>
    [Fact(Timeout = 120_000)]
    public async Task FileResolution_StillServes_AViewerWhoMayReadTheNode()
    {
        var granted = await ContentFileResolver.Resolve(Mesh, $"{Space}/content/Secret/b.txt", As(Insider))
            .Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
        granted.Resolution.Should().NotBeNull();
        granted.Resolution?.FilePath.Should().Be("Secret/b.txt");
    }

    /// <summary>
    /// An upload into a folder that names a node is a write to THAT node: an editor of the space whose
    /// grant the child's policy cuts is refused there and nothing lands on disk, while a plain folder of
    /// the same collection (the positive control) still accepts the same editor's upload.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task Upload_IntoTheFolderOfANodeTheEditorMayNotEdit_IsRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        string refused, accepted;
        using (Access.SwitchAccessContext(As(SpaceEditor)))
        {
            refused = await new MeshOperations(Mesh).Upload($"{Space}/content/Secret/planted.txt", "x"u8.ToArray())
                .Timeout(TestTimeouts.Convergence).Await(ct);
            accepted = await new MeshOperations(Mesh).Upload($"{Space}/content/images/fine.txt", "y"u8.ToArray())
                .Timeout(TestTimeouts.Convergence).Await(ct);
        }
        Output.WriteLine($"refused: {refused}");
        Output.WriteLine($"accepted: {accepted}");

        refused.Should().StartWith("Error: Access denied", "Secret's folder is Secret's content, and the editor holds no grant there");
        File.Exists(Path.Combine(_root, "Secret", "planted.txt")).Should().BeFalse("a refused upload writes nothing");
        accepted.Should().NotStartWith("Error", "a folder that names no node is the owner's, which the editor may write");
        File.Exists(Path.Combine(_root, "images", "fine.txt")).Should().BeTrue();
    }

    /// <summary>
    /// 🚨 MeshWeaver#9696: the folder rule is decided ON THE DELIVERY, at the owning hub — not only by the
    /// caller's pre-flight. A write posted straight to the owner (no pre-flight at all: exactly what a
    /// grant revoked, or a child policy tightened, between the pre-flight and the delivery leaves) by an
    /// editor of the space into the folder of a child they may not edit is refused there, and nothing
    /// lands. Before the fix the owner's gate decided Update on the OWNER alone and the bytes were stored.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AWriteStraightToTheOwner_IntoTheFolderOfANodeTheEditorMayNotEdit_IsRefusedOnTheDelivery()
    {
        var answer = await GetClient()
            .SaveContentFile(Space)
            .To(ContentCollectionsExtensions.DefaultCollectionName, "Secret/direct.txt")
            .WithAccessContext(As(SpaceEditor))
            .Post("planted"u8.ToArray())
            .Timeout(TestTimeouts.Convergence)
            .Await(TestContext.Current.CancellationToken);
        Output.WriteLine($"direct into Secret: success={answer.Success} error={answer.Error}");

        answer.Success.Should().BeFalse("Secret's folder is Secret's content, and the owner re-decides it on the delivery");
        answer.Error.Should().Contain("Access denied").And.Contain("Nothing was written");
        File.Exists(Path.Combine(_root, "Secret", "direct.txt")).Should().BeFalse("a refused write stores nothing");
    }

    /// <summary>
    /// NEGATIVE CONTROL for the delivery-side folder rule: the same editor's direct write, on the same
    /// path, into a (nested) folder that names no node is stored — so the refusal above is the folder
    /// rule, not a direct write that could never have landed.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AWriteStraightToTheOwner_IntoAPlainFolder_IsStored()
    {
        var answer = await GetClient()
            .SaveContentFile(Space)
            .To(ContentCollectionsExtensions.DefaultCollectionName, "images/nested/direct.txt")
            .WithAccessContext(As(SpaceEditor))
            .Post("fine"u8.ToArray())
            .Timeout(TestTimeouts.Convergence)
            .Await(TestContext.Current.CancellationToken);
        Output.WriteLine($"direct into images: success={answer.Success} error={answer.Error}");

        answer.Success.Should().BeTrue($"a folder that names no node is the owner's, which the editor may write ({answer.Error})");
        File.Exists(Path.Combine(_root, "images", "nested", "direct.txt")).Should().BeTrue();
    }

    /// <summary>
    /// 🚨 Plugins#7906: a content DELETE posted to the owner is decided on Delete of the OWNER only by its gate.
    /// The folder <c>Secret</c> is Secret's content, so an admin of the space who may read but not update
    /// Secret must not delete it, nor a file in it.
    /// </summary>
    [Theory(Timeout = 120_000)]
    [InlineData("Secret/b.txt")]
    [InlineData("Secret")]
    public async Task ADeleteStraightToTheOwner_InTheFolderOfANodeTheAdminMayNotUpdate_IsRefused(string path)
    {
        var answer = await DeleteAs(SpaceAdmin, path, TestContext.Current.CancellationToken);
        Output.WriteLine($"delete {path}: success={answer.Success} deleted={answer.ItemsDeleted} error={answer.Error}");

        answer.Success.Should().BeFalse("Secret's folder is Secret's content; deleting it needs Update on Secret");
        answer.Error.Should().Contain("Access denied").And.Contain("Nothing was deleted");
        File.Exists(Path.Combine(_root, "Secret", "b.txt")).Should().BeTrue("a refused delete removes nothing");
    }

    /// <summary>A delete through a node the caller cannot even READ answers as absent — the refusal confirms nothing.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ADeleteInTheFolderOfAnUnreadableNode_AnswersAsAbsent_AndRemovesNothing()
    {
        var answer = await DeleteAs(BlindAdmin, "Secret/b.txt", TestContext.Current.CancellationToken);
        Output.WriteLine($"blind delete: success={answer.Success} deleted={answer.ItemsDeleted} error={answer.Error}");

        answer.ItemsDeleted.Should().Be(0);
        (answer.Error ?? "").Should().NotContain("Secret", "the refusal must not name a node the caller cannot read");
        File.Exists(Path.Combine(_root, "Secret", "b.txt")).Should().BeTrue();
    }

    /// <summary>NEGATIVE CONTROL: the same admin's delete of a file in a folder that names no node goes through.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ADeleteStraightToTheOwner_InAPlainFolder_IsApplied()
    {
        var answer = await DeleteAs(SpaceAdmin, "images/c.txt", TestContext.Current.CancellationToken);
        Output.WriteLine($"delete images: success={answer.Success} deleted={answer.ItemsDeleted} error={answer.Error}");

        answer.Success.Should().BeTrue(answer.Error ?? "");
        answer.ItemsDeleted.Should().Be(1);
        File.Exists(Path.Combine(_root, "images", "c.txt")).Should().BeFalse();
    }

    /// <summary>
    /// 🚨 Plugins#7906: a content SYNC whose target folder names a node the editor may not update writes nothing.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ASyncIntoTheFolderOfANodeTheEditorMayNotEdit_IsRefused()
    {
        var answer = await SyncAs(SpaceEditor, "Secret", mirror: false, TestContext.Current.CancellationToken);
        Output.WriteLine($"sync into Secret: success={answer.Success} error={answer.Error}");

        answer.Success.Should().BeFalse("Secret's folder is Secret's content");
        answer.Error.Should().Contain("Access denied");
        File.Exists(Path.Combine(_root, "Secret", "synced.txt")).Should().BeFalse();
    }

    /// <summary>NEGATIVE CONTROL: the same editor's sync into a folder that names no node is stored.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ASyncIntoAPlainFolder_IsStored()
    {
        var answer = await SyncAs(SpaceEditor, "images", mirror: false, TestContext.Current.CancellationToken);
        Output.WriteLine($"sync into images: success={answer.Success} error={answer.Error}");

        answer.Success.Should().BeTrue(answer.Error ?? "");
        File.Exists(Path.Combine(_root, "images", "synced.txt")).Should().BeTrue();
    }

    /// <summary>
    /// 🚨 Plugins#7906: a MIRROR sync at the collection root prunes what it does not carry — but never a file
    /// in the folder of a node the syncing identity may not update. The plain folder's file IS pruned (the
    /// control: the prune ran).
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AMirrorSync_KeepsTheFilesOfANodeTheAdminMayNotUpdate_ButPrunesThePlainFolder()
    {
        var answer = await SyncAs(SpaceAdmin, "", mirror: true, TestContext.Current.CancellationToken);
        Output.WriteLine($"mirror at root: success={answer.Success} error={answer.Error}");

        answer.Success.Should().BeTrue(answer.Error ?? "");
        File.Exists(Path.Combine(_root, "synced.txt")).Should().BeTrue();
        File.Exists(Path.Combine(_root, "images", "c.txt")).Should().BeFalse("the plain folder is the owner's to prune");
        File.Exists(Path.Combine(_root, "Secret", "b.txt")).Should().BeTrue("Secret's content is not the admin's to prune");
    }

    private Task<DeleteContentResponse> DeleteAs(string user, string path, System.Threading.CancellationToken ct)
        => GetClient()
            .Observe(new DeleteContentRequest(ContentCollectionsExtensions.DefaultCollectionName, path),
                o => o.WithTarget(new Address(Space)).WithAccessContext(As(user)))
            .Select(d => d.Message)
            .Take(1)
            .Timeout(TestTimeouts.Convergence)
            .Await(ct);

    private Task<ImportContentResponse> SyncAs(string user, string targetPath, bool mirror, System.Threading.CancellationToken ct)
        => GetClient().SyncContentFiles(Space)
            .To(ContentCollectionsExtensions.DefaultCollectionName, targetPath)
            .WithAccessContext(As(user))
            .Add("synced.txt", "synced"u8.ToArray())
            .Mirror(mirror)
            .Post()
            .Timeout(TestTimeouts.Convergence)
            .FirstAsync()
            .Await(ct);

    /// <summary>
    /// The <c>content:</c> completion walks the collection judging each level's folders in ONE decision,
    /// on each folder's own scope (its ancestors were judged on the way down — MeshWeaver#9696): the
    /// reader is offered no file of <c>Secret</c>, while the insider (the negative control) still is.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ContentCompletion_OffersNoFileOfAnUnreadableNode_ButStillTheInsider()
    {
        var ct = TestContext.Current.CancellationToken;
        var reader = await CompleteAs(Reader, ct);
        reader.Should().Contain(i => i.Contains("a.txt"), "Open is readable");
        reader.Should().Contain(i => i.Contains("c.txt"), "a plain folder is the owner's");
        reader.Should().NotContain(i => i.Contains("b.txt"), "Secret's folder is Secret, which the reader cannot read");

        var insider = await CompleteAs(Insider, ct);
        insider.Should().Contain(i => i.Contains("b.txt"), "the insider reads Secret");
    }

    private async Task<string[]> CompleteAs(string user, System.Threading.CancellationToken ct)
    {
        var delivery = await GetClient()
            .Observe(new MeshWeaver.Data.Completion.AutocompleteRequest("@content:", Space),
                o => o.WithTarget(new Address(Space)).WithAccessContext(As(user)))
            .Take(1)
            .Timeout(TestTimeouts.Convergence)
            .Await(ct);
        var items = (delivery.Message as MeshWeaver.Data.Completion.AutocompleteResponse)?.Items ?? [];
        Output.WriteLine($"{user}: {string.Join(" | ", items.Select(i => i.InsertText))}");
        return [.. items.Select(i => i.InsertText)];
    }

    /// <summary>A context that exists but names nobody is the anonymous viewer, never an empty id.</summary>
    [Fact]
    public void ViewerOf_ANamelessCaller_IsAnonymous()
    {
        NodeFolderAccess.ViewerOf(Mesh, new AccessContext()).Should().Be(WellKnownUsers.Anonymous);
        NodeFolderAccess.ViewerOf(Mesh, new AccessContext { ObjectId = "someone", IsVirtual = true })
            .Should().Be(WellKnownUsers.Anonymous);
        NodeFolderAccess.ViewerOf(Mesh, As(Reader)).Should().Be(Reader);
    }

    /// <summary>The rule itself, pure: one node path per segment.</summary>
    [Fact]
    public void NodePathsAlong_NamesOneNodePerSegment()
    {
        NodeFolderAccess.NodePathsAlong("S", "a/b/c.txt").Should().Equal("S/a", "S/a/b", "S/a/b/c.txt");
        NodeFolderAccess.NodePathsAlong("S", "/").Should().BeEmpty();
        NodeFolderAccess.NodePathsAlong("S/", @"a\b").Should().Equal("S/a", "S/a/b");
    }

    private async Task<string[]> ListAs(string user, string path, System.Threading.CancellationToken ct)
    {
        string answer;
        using (Access.SwitchAccessContext(As(user)))
            answer = await new MeshOperations(Mesh).ContentList(path)
                .Timeout(TestTimeouts.Convergence).Await(ct);
        Output.WriteLine($"{user}: {answer}");
        answer.Should().NotStartWith("Error", "the space's collection is readable to both viewers");
        using var doc = JsonDocument.Parse(answer);
        return [.. doc.RootElement.GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("name").GetString() ?? "")];
    }
}
