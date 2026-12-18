using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Graph.Security;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Markdown;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 <b>The platform terms node is written with TYPED content, so a create from any hub passes the
/// content-discriminator guard (MeshWeaver#9567).</b>
///
/// <para><see cref="InstanceConsentService"/> created <c>Admin/Terms</c> with an anonymous object
/// (<c>new { content = … }</c>). It passed only because the service runs on the root mesh hub. A write
/// from a NODE hub serializes the content across the hub boundary, its <c>$type</c> becomes the
/// anonymous CLR name, and <see cref="ContentDiscriminatorValidator"/> refuses the create — exactly
/// what happened to the privacy statement's seed for <c>Admin/Privacy</c>.</para>
///
/// <para>The typed node is serialized the way a hub boundary does (polymorphically, with the mesh's
/// own options) and the guard is handed that <see cref="JsonElement"/>. <b>Negative controls:</b>
/// <see cref="AnAnonymousContentObject_CrossingAHub_IsRefused"/> hands the guard the old shape and is
/// refused, so the guard is armed; and with the fix reverted (the anonymous object back in
/// <see cref="InstanceConsentService.DefaultTermsNode"/>)
/// <see cref="TheTermsNode_CarriesMarkdownContent_WithTheDefaultTerms"/> fails.</para>
/// </summary>
public class DefaultTermsNodeIsTypedContentTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private ContentDiscriminatorValidator Guard =>
        Mesh.ServiceProvider.GetServices<INodeValidator>()
            .OfType<ContentDiscriminatorValidator>()
            .Single();

    // The shape a create arrives in after crossing a hub: the content serialized POLYMORPHICALLY
    // (as object, so the writing hub's registry stamps its $type) and read back as a raw JsonElement.
    private MeshNode AcrossAHub(MeshNode node) => node with
    {
        Content = JsonSerializer.SerializeToElement<object?>(node.Content, Mesh.JsonSerializerOptions),
    };

    [Fact]
    public void TheTermsNode_CarriesMarkdownContent_WithTheDefaultTerms()
    {
        var node = InstanceConsentService.DefaultTermsNode();

        node.Path.Should().Be(InstanceConsentService.TermsPath);
        node.NodeType.Should().Be("Markdown");
        node.Content.Should().BeOfType<MarkdownContent>(
            "the Markdown NodeType declares MarkdownContent; an anonymous object has no discriminator any registry resolves");
        ((MarkdownContent)node.Content!).Content.Should().Be(InstanceConsentService.DefaultTerms);
    }

    [Fact(Timeout = 30000)]
    public async Task TheTermsNode_CrossingAHub_PassesTheContentGuard()
    {
        var result = await Guard
            .Validate(new NodeValidationContext
            { Operation = NodeOperation.Create, Node = AcrossAHub(InstanceConsentService.DefaultTermsNode()) })
            .Should().Emit(cancellationToken: TestContext.Current.CancellationToken);

        AcrossAHub(InstanceConsentService.DefaultTermsNode()).Content.Should().BeOfType<JsonElement>()
            .Which.GetProperty("$type").GetString().Should().Be(nameof(MarkdownContent));
        result.IsValid.Should().BeTrue(
            $"typed MarkdownContent serializes with a discriminator the static registry resolves, got: {result.ErrorMessage}");
    }

    /// <summary>
    /// The old shape as it reaches the validating hub from ANOTHER hub: the discriminator the writing
    /// hub's registry gave the anonymous object, which this hub's registry never saw. (Serializing it
    /// here would register the anonymous type on this same registry and prove nothing.) The literal is
    /// the one the production refusal for <c>Admin/Privacy</c> named.
    /// </summary>
    [Fact(Timeout = 30000)]
    public async Task AnAnonymousContentObject_CrossingAHub_IsRefused()
    {
        var anonymous = InstanceConsentService.DefaultTermsNode() with
        {
            Content = JsonSerializer.SerializeToElement(new Dictionary<string, string>
            {
                ["$type"] = "<>f__AnonymousType0`1[String]",
                ["content"] = InstanceConsentService.DefaultTerms,
            }),
        };

        var result = await Guard
            .Validate(new NodeValidationContext { Operation = NodeOperation.Create, Node = anonymous })
            .Should().Emit(cancellationToken: TestContext.Current.CancellationToken);

        result.IsValid.Should().BeFalse(
            "the old shape — an anonymous object written from another hub — is refused by the guard; "
            + "this is the failure the typed content avoids");
    }
}
