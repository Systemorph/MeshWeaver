using System.Reactive;
using System.Reactive.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using MeshWeaver.Data;
using MeshWeaver.Layout;
using MeshWeaver.Messaging;

namespace MeshWeaver.Mesh;

/// <summary>
/// <see cref="INodeBoundFields"/> over <see cref="MeshNodeBindingExtensions"/>: the same read and the same
/// per-field write a node-bound form control uses, so both sides see one source of truth.
/// </summary>
internal sealed class NodeBoundFields : INodeBoundFields
{
    /// <inheritdoc />
    public IObservable<JsonElement?> Observe(IMessageHub hub, string dataContext, string field)
    {
        var (nodePath, bindContent, subPath) = Parse(dataContext);
        return MeshNodeBindingExtensions
            .Bind(hub, nodePath, bindContent, subPath, new JsonPointerReference(field))
            .Select(value => value as JsonElement?);
    }

    /// <inheritdoc />
    public IObservable<Unit> Update(
        IMessageHub hub, string dataContext, string field, Func<JsonElement?, JsonNode?> change)
    {
        var (nodePath, bindContent, subPath) = Parse(dataContext);
        return MeshNodeBindingExtensions
            .Update(hub, nodePath, bindContent, subPath, new JsonPointerReference(field), change)
            .Take(1)
            .Select(_ => Unit.Default);
    }

    private static (string NodePath, bool BindContent, string? SubPath) Parse(string dataContext)
        => LayoutAreaReference.TryParseMeshNodeDataContext(dataContext)
           ?? throw new ArgumentException($"'{dataContext}' is not a node-bound data context.", nameof(dataContext));
}
