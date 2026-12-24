using System.Reactive;
using System.Text.Json;
using System.Text.Json.Nodes;
using MeshWeaver.Data;
using MeshWeaver.Messaging;

namespace MeshWeaver.Layout;

/// <summary>
/// Reads and writes one field of a mesh node from SERVER-side layout code, for a node-bound data context
/// (<see cref="LayoutAreaReference.MeshNodePrefix"/>). A form control carries that context to the GUI,
/// which binds it; a section whose buttons edit a value on the hub (a [MeshNodeCollection] list) needs
/// the same binding there. The layout assembly sits below the mesh, which implements this.
/// </summary>
public interface INodeBoundFields
{
    /// <summary>The live value of <paramref name="field"/> on the bound node; null while it has none.</summary>
    /// <param name="hub">The hub the node is read from.</param>
    /// <param name="dataContext">The node-bound data context.</param>
    /// <param name="field">The field, relative to the data context.</param>
    /// <returns>The value now and after every later change of the node.</returns>
    IObservable<JsonElement?> Observe(IMessageHub hub, string dataContext, string field);

    /// <summary>
    /// Changes <paramref name="field"/> on the bound node, from the value the node holds at the moment of
    /// the write; every other field keeps its value. Cold: the write runs on subscribe.
    /// </summary>
    /// <param name="hub">The hub the write is issued from.</param>
    /// <param name="dataContext">The node-bound data context.</param>
    /// <param name="field">The field, relative to the data context.</param>
    /// <param name="change">The new value for the current one; null leaves the node as it is.</param>
    /// <returns>Emits once when the node has taken the write; faults when it was refused.</returns>
    IObservable<Unit> Update(
        IMessageHub hub, string dataContext, string field, Func<JsonElement?, JsonNode?> change);
}
