using System;
using System.Linq;
using System.Text.Json;
using MeshWeaver.Domain;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Messaging.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 <b>#9141: one untypeable read of a STATIC platform type during the boot window kept the
/// replica's <c>content-types</c> check Degraded for the life of the process.</b> Measured on a
/// control replica (2026-11-09): <c>Space ×1 between 14:10:25Z and 14:10:25Z</c>, still reported 35
/// minutes later while its siblings read Healthy. An entry was cleared only when the mesh-wide
/// content-type registry — which holds DYNAMIC types — recovered a later read, and
/// <see cref="ContentDegradationRegistry.Unresolved"/> re-asks only that registry. A static type is
/// never in it, so every later read of <c>Space</c> typed cleanly on the hub's own options and the
/// entry stayed.
///
/// <para>Pinned through the production read seams with a real <see cref="ITypeRegistry"/> and a real
/// <see cref="MeshContentTypeRegistry"/> — no mocking. The static registration arrives between the
/// two reads, as it does when the boot registration race resolves. Negative control: before the
/// fix the second (typed) read left the entry in <see cref="ContentDegradationRegistry.Unresolved"/>.</para>
/// </summary>
public class ABootWindowDegradationClearsOnATypedReadTest
{
    /// <summary>Stand-in for a built-in platform content type (the <c>Space</c> shape).</summary>
    public record StaticPlatformProbeContent(string Title);

    private const string ProbeNodeType = "Probe/StaticPlatformType";

    /// <summary>The two read seams that can degrade content.</summary>
    public static TheoryData<string> Seams() => ["GetStream", "GetQuery"];

    private static MeshNode ProbeNode(string id) =>
        new(id, "Probe")
        {
            NodeType = ProbeNodeType,
            Content = JsonSerializer.Deserialize<JsonElement>(
                $$"""{"$type":"{{nameof(StaticPlatformProbeContent)}}","title":"read at boot"}"""),
        };

    private static MeshNode Read(
        string seam, MeshNode node, ITypeRegistry types, IMeshContentTypeRegistry contentTypes,
        ContentDegradationRegistry degradations)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new ObjectPolymorphicConverter(
            types, NullLogger<ObjectPolymorphicConverter>.Instance, contentTypeRegistry: contentTypes));
        return seam switch
        {
            "GetStream" => MeshNodeStreamCache.ConvertContentJsonElementToTyped(
                node, options, NullLogger.Instance, contentTypes, degradations),
            "GetQuery" => MeshNodeStreamCache.DeserializeContent(
                node, options, NullLogger.Instance, contentTypes, degradations),
            _ => throw new ArgumentOutOfRangeException(nameof(seam), seam, "unknown read seam"),
        };
    }

    /// <summary>
    /// The measured shape: a read degrades while the static type is not yet registered, the
    /// registration lands, a later read of the same type types — and the type leaves
    /// <c>/health</c>'s verdict.
    /// </summary>
    /// <param name="seam">The read seam under test.</param>
    [Theory]
    [MemberData(nameof(Seams))]
    public void AStaticTypeThatDegradedOnce_LeavesTheVerdict_WhenALaterReadTypes(string seam)
    {
        var types = MessageHubExtensions.CreateTypeRegistry();
        var contentTypes = new MeshContentTypeRegistry();
        var degradations = new ContentDegradationRegistry();

        var first = Read(seam, ProbeNode("early"), types, contentTypes, degradations);
        Assert.IsType<JsonElement>(first.Content);
        Assert.Single(degradations.Unresolved(contentTypes));

        // The boot registration race resolves: the platform type is registered on the reading hub.
        types.WithType(typeof(StaticPlatformProbeContent), nameof(StaticPlatformProbeContent));

        var later = Read(seam, ProbeNode("later"), types, contentTypes, degradations);
        Assert.IsType<StaticPlatformProbeContent>(later.Content);
        Assert.Empty(degradations.Unresolved(contentTypes));
        Assert.True(degradations.IsEmpty);
    }

    /// <summary>
    /// A bind failure is a fact about ONE node's bytes: another node of the same type typing
    /// cleanly does not cure it, so the entry stays.
    /// </summary>
    [Fact]
    public void ABindFailure_IsNotClearedByAnotherNodeTypingCleanly()
    {
        var degradations = new ContentDegradationRegistry();
        degradations.RecordClassified(ProbeNodeType, "Probe/broken", "seam", "X", unboundContentType: "X");

        degradations.ClearAfterTypedRead(ProbeNodeType);

        var kept = Assert.Single(degradations.Snapshot());
        Assert.Equal("X", kept.UnboundContentType);
    }

    /// <summary>A typed read of a type nothing recorded, or with no NodeType, is a no-op.</summary>
    [Fact]
    public void ATypedReadOfAnUnrecordedType_ChangesNothing()
    {
        var degradations = new ContentDegradationRegistry();
        degradations.Record("Other/Type", "Probe/x", "seam");

        degradations.ClearAfterTypedRead(ProbeNodeType);
        degradations.ClearAfterTypedRead(null);
        degradations.ClearAfterTypedRead("");

        Assert.Equal("Other/Type", Assert.Single(degradations.Snapshot()).NodeType);
        Assert.Equal(1, degradations.Snapshot().Single().Count);
    }
}
