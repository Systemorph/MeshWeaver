using System.Collections.Immutable;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// The provenance line's segments align their label and value at the TOP, never the centre (2026-12-05: "why is
/// 'type' not vertically aligned"). A <c>Label</c> renders a paragraph with a 16px bottom margin — a 36px box —
/// while the type value is a <c>Link</c> of 20px, so a centred segment dropped "Markdown" 8px below "Type:".
/// Measured on partnerre.meshweaver.cloud/PlatformGuide/DeploymentGuide: text tops 195 / 203 centred, 195 / 195
/// top-aligned. Created and Updated pair two Labels and were level either way.
/// </summary>
public class MetaRowAlignmentTest
{
    [Fact]
    public void EverySegmentAlignsLabelAndValueAtTheTop()
    {
        var line = MetaLine.Of(
        [
            new NodeMetaEntry(MeshNodeLayoutAreas.MetaTypeKey, "Markdown", "/Type/Markdown/Configuration"),
            new NodeMetaEntry(MeshNodeLayoutAreas.MetaCreatedKey, "2026-09-27 16:39"),
            new NodeMetaEntry(MeshNodeLayoutAreas.MetaUpdatedKey, "2026-11-26 07:35"),
        ], "en");

        foreach (var style in new[] { line.TypeStyle, line.CreatedStyle, line.ChangedStyle })
        {
            style.Should().Contain("align-items: flex-start", "a Label's box is taller than the type Link's");
            style.Should().NotContain("center");
        }
    }
}
