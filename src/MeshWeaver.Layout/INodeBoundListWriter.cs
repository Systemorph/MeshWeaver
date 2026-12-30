using System.Reactive;
using System.Text.Json.Nodes;
using MeshWeaver.Messaging;

namespace MeshWeaver.Layout;

/// <summary>
/// Adds and removes the elements of an array that lives in a mesh node, for a list bound to the node
/// (<see cref="Data.LayoutAreaReference.GetMeshNodeDataContext"/>). The layout package knows the
/// binding but not the node stream, so the mesh supplies the implementation; a hub without one
/// (no mesh) shows such a list read-only.
/// </summary>
public interface INodeBoundListWriter
{
    /// <summary>Appends <paramref name="item"/> to the array, creating the array when it is absent.</summary>
    /// <param name="hub">The hub the write is issued from.</param>
    /// <param name="listDataContext">The node-bound data context of the array itself.</param>
    /// <param name="item">The new element.</param>
    /// <returns>Emits once when the write is accepted; faults when it is refused. Cold.</returns>
    IObservable<Unit> Add(IMessageHub hub, string listDataContext, JsonObject item);

    /// <summary>
    /// Removes the element the person saw as <paramref name="row"/>, wherever it stands now. Faults,
    /// and removes nothing, when that row can no longer be told from the others.
    /// </summary>
    /// <param name="hub">The hub the write is issued from.</param>
    /// <param name="listDataContext">The node-bound data context of the array itself.</param>
    /// <param name="row">The row as the client rendered it.</param>
    /// <returns>Emits once when the write is accepted; faults when it is refused. Cold.</returns>
    IObservable<Unit> Remove(IMessageHub hub, string listDataContext, RowContext row);
}
