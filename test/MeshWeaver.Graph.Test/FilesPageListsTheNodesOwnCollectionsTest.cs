using System.Linq;
using MeshWeaver.ContentCollections;
using MeshWeaver.Messaging;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// <c>/{node}/Files</c> shows the node's OWN files, opening on the collection <c>/{node}/content</c>
/// shows (MeshWeaver#9397). A hub's content service also holds collections it only BORROWED —
/// another node's, registered under a qualified name by an upload, a listing or a file browser that
/// ran on it — and those turned the page into a browser over other nodes.
/// </summary>
public class FilesPageListsTheNodesOwnCollectionsTest
{
    private static readonly Address Owner = new("ACME");

    private static ContentCollectionConfig Config(string name, Address? address, bool editable = true)
        => new() { Name = name, SourceType = "FileSystem", Address = address, IsEditable = editable };

    [Fact]
    public void BorrowedCollections_OfOtherNodes_AreNotListed()
    {
        var own = Config("attachments", Owner);
        var borrowed = Config("content", null).Borrowed("Globex/content", new Address("Globex"));

        var listed = MeshNodeLayoutAreas.FilesCollections([own, borrowed], Owner);

        Assert.Equal(["attachments"], listed.Select(c => c.Name));
    }

    [Fact]
    public void TheDefaultCollection_IsListedFirst_TheRestInDeclaredOrder()
    {
        var listed = MeshNodeLayoutAreas.FilesCollections(
            [Config("attachments", Owner), Config("images", null), Config(ContentCollectionsExtensions.DefaultCollectionName, Owner)],
            Owner);

        Assert.Equal([ContentCollectionsExtensions.DefaultCollectionName, "attachments", "images"], listed.Select(c => c.Name));
    }

    [Fact]
    public void ReadOnlyCollections_AreNotListed_AndNoConfigsListNothing()
    {
        Assert.Empty(MeshNodeLayoutAreas.FilesCollections([Config("static", Owner, editable: false)], Owner));
        Assert.Empty(MeshNodeLayoutAreas.FilesCollections(null, Owner));
    }

    /// <summary>
    /// The Documents area shows the same files with nothing that changes them, and opens a folder in
    /// place: an embedding page is never left for a page of the browser.
    /// </summary>
    [Fact]
    public void TheDocumentsArea_IsReadOnly_AndNavigatesInPlace()
    {
        var browser = MeshNodeLayoutAreas.DocumentsBrowser(Config("content", Owner), Owner);

        Assert.True(browser.ReadOnly);
        Assert.Equal("content", browser.Collection);
        Assert.Equal(Owner.ToString(), browser.NodePath);
        Assert.Null(browser.UrlBasePath);
    }
}
