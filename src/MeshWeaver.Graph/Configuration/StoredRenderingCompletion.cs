using MeshWeaver.Markdown;
using MeshWeaver.Mesh;

namespace MeshWeaver.Graph.Configuration;

/// <summary>
/// Keeps a page's text and its stored rendering together at the owner's commit point, for every route that
/// changes the text (Systemorph/MeshWeaver#10529): <see cref="MarkdownBody.WithoutOutdatedRendering"/>.
/// </summary>
internal sealed class StoredRenderingCompletion : IEntityCommitCompletion
{
    /// <inheritdoc />
    public object Complete(string collection, object before, object after)
        => before is MeshNode previous && after is MeshNode next
            ? MarkdownBody.WithoutOutdatedRendering(previous, next)
            : after;
}
