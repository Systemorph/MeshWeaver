using System;
using System.IO;
using System.Linq;
using MeshWeaver.Fixture;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.ContentCollections.Test;

/// <summary>
/// 🚨 A collection the ROOT hub borrows to move bytes (an upload, a listing, an export, a staging
/// transfer registers <c>{node}/{collection}</c> in the caller's own content service) must not
/// appear on any other node's Files page. Every node hub inherits the root's child-visible
/// collections, and the qualified copy used to keep the owner's <c>ExposeInChildren = true</c>:
/// after an upload to one client's partition, an unrelated node's Files page showed one file
/// browser per partition anyone had uploaded to — another client's files among them.
/// </summary>
public class BorrowedCollectionStaysHiddenTest(ITestOutputHelper output) : HubTestBase(output)
{
    private readonly string _ownerPath = Path.Combine(AppContext.BaseDirectory, "Files", "Borrowed");

    protected override MessageHubConfiguration ConfigureMesh(MessageHubConfiguration configuration)
        => configuration.AddContentCollections();

    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration)
        => configuration.AddContentCollections();

    /// <summary>The owner's collection exactly as an owner declares it: user-facing, child-visible.</summary>
    private ContentCollectionConfig OwnersCollection() => new()
    {
        Name = "content",
        SourceType = "FileSystem",
        BasePath = _ownerPath,
        IsEditable = true,
        ExposeInChildren = true,
        Address = new Address("OtherClient"),
    };

    [Fact]
    public void ABorrowedRegistration_IsNotChildVisible_ButKeepsEverythingElse()
    {
        var owners = OwnersCollection();

        var borrowed = owners.Borrowed("OtherClient/content", new Address("OtherClient"));

        borrowed.ExposeInChildren.Should().BeFalse("a borrowed copy is the borrower's private handle");
        borrowed.Name.Should().Be("OtherClient/content");
        borrowed.Address!.Path.Should().Be("OtherClient");
        borrowed.BasePath.Should().Be(owners.BasePath, "it must still open the owner's store");
        borrowed.IsEditable.Should().BeTrue("the borrower writes through it");
        owners.ExposeInChildren.Should().BeTrue("borrowing must not change the owner's own config");
    }

    [Fact]
    public void ACollectionTheRootBorrows_DoesNotReachAChildNodesListing()
    {
        var root = Mesh.ServiceProvider.GetRequiredService<IContentService>();
        var node = GetClient().ServiceProvider.GetRequiredService<IContentService>();

        root.AddConfiguration(OwnersCollection().Borrowed("OtherClient/content", new Address("OtherClient")));

        node.GetAllCollectionConfigs().Should().NotContain(c => c.Name == "OtherClient/content",
            "another partition's files must never show on this node's Files page");
        root.GetCollectionConfig("OtherClient/content").Should().NotBeNull(
            "the borrower still finds its registration by name — that is all it registered it for");
    }

    [Fact]
    public void NegativeControl_AChildVisibleRootCollection_DoesReachTheChild()
    {
        // Without this, the test above would pass on a fixture where nothing inherits at all.
        var root = Mesh.ServiceProvider.GetRequiredService<IContentService>();
        var node = GetClient().ServiceProvider.GetRequiredService<IContentService>();

        root.AddConfiguration(OwnersCollection() with { Name = "shared" });

        node.GetAllCollectionConfigs().Should().Contain(c => c.Name == "shared");
    }
}
