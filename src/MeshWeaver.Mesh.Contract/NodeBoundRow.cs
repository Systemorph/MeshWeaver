using System.Globalization;
using System.Reactive;
using System.Reactive.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using MeshWeaver.Data;
using MeshWeaver.Layout;
using MeshWeaver.Messaging;

namespace MeshWeaver.Mesh;

/// <summary>
/// Finds the row a person acted on in the CURRENT array of a node. The client addresses a row by its
/// position; between the render and the write another writer may have removed or inserted a row, and
/// the same position then holds a different one (MeshWeaver#9585).
/// </summary>
internal static class NodeBoundRow
{
    /// <summary>
    /// The sub path of the row that <paramref name="row"/> describes, as it stands now — or null when
    /// <paramref name="subPath"/> names no array position (a control outside any row).
    /// </summary>
    /// <exception cref="InvalidOperationException">The row cannot be told from the others any more, or
    /// the write names a position without saying which row was rendered there.</exception>
    public static string? Resolve(
        JsonObject root, string? subPath, string field, RowContext? row, JsonSerializerOptions options)
    {
        if (subPath?.LastIndexOf('/') is not (> 0 and var cut)
            || !int.TryParse(subPath[(cut + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var position))
            return null;
        var list = subPath[..cut];
        if (MeshNodeBindingExtensions.Navigate(root, list) is not JsonArray rows)
            return null; // the write itself refuses a shape it cannot traverse
        // A renderer that does not hand its row over (one older than WriteInRow) must not write by
        // position: another writer's insert or removal would send the text to somebody else's row.
        if (row?.Index != position)
            throw new InvalidOperationException(
                "The write names a position in a list but not the row that was shown there. Nothing was written.");
        var edited = field.TrimStart('/').Split('/')[0];
        return $"{list}/{Locate(rows, row, edited, options).ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>The position of <paramref name="row"/> in <paramref name="rows"/> now.</summary>
    /// <param name="rows">The current array.</param>
    /// <param name="row">The row as rendered.</param>
    /// <param name="editedField">The field being written, which the comparison leaves out: a fast
    /// typist is ahead of the render, so its rendered value is allowed to be old.</param>
    /// <param name="options">The hub's serializer options.</param>
    /// <exception cref="InvalidOperationException">The row cannot be told from the others any more.</exception>
    public static int Locate(JsonArray rows, RowContext row, string? editedField, JsonSerializerOptions options)
    {
        var rendered = row.Value is null ? null : JsonSerializer.SerializeToNode(row.Value, options);
        bool Same(JsonNode? candidate) => SameRow(candidate, rendered, editedField);

        if (row.Index is { } index && index >= 0 && index < rows.Count)
        {
            if (Same(rows[index]))
                return index;
            // Same number of rows and the rendered row is nowhere else: it was edited in place (its
            // own previous field, whose echo has not been rendered yet), not moved.
            if (row.Count == rows.Count && (IsBlank(rendered, editedField) || !rows.Any(Same)))
                return index;
        }

        var matches = Enumerable.Range(0, rows.Count).Where(i => Same(rows[i])).Take(2).ToArray();
        // A removal may take any of several identical rows: the result is the same. A field write may not.
        if (matches.Length == 1 || (matches.Length > 1 && editedField is null))
            return matches[0];
        throw new InvalidOperationException(
            "The list changed while this row was being edited, and the row is not in it any more. Nothing was written.");
    }

    private static bool SameRow(JsonNode? a, JsonNode? b, string? leaveOut)
    {
        if (a is not JsonObject x || b is not JsonObject y)
            return JsonNode.DeepEquals(a, b);
        var left = Members(x, leaveOut);
        var right = Members(y, leaveOut);
        return left.Count == right.Count
               && left.All(m => right.TryGetValue(m.Key, out var other) && JsonNode.DeepEquals(m.Value, other));
    }

    /// <summary>No member besides the edited one says anything: such a row identifies nothing.</summary>
    private static bool IsBlank(JsonNode? row, string? leaveOut)
        => row is not JsonObject obj || Members(obj, leaveOut).Values.All(v =>
            v is JsonValue value && value.TryGetValue<string>(out var text) && text.Length == 0);

    /// <summary>The members that carry a value. A null member and an absent one are the same thing:
    /// the hub serializer omits nulls, raw stored JSON may spell them out.</summary>
    private static Dictionary<string, JsonNode> Members(JsonObject row, string? leaveOut)
    {
        var members = new Dictionary<string, JsonNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in row)
            if (value is not null && name != "$type" && !string.Equals(name, leaveOut, StringComparison.OrdinalIgnoreCase))
                members[name] = value;
        return members;
    }
}

/// <summary>The mesh's <see cref="INodeBoundListWriter"/>: both operations are one read-modify-write
/// of the node through its own stream, so a concurrent edit of another row is kept.</summary>
public sealed class NodeBoundListWriter : INodeBoundListWriter
{
    /// <inheritdoc />
    public IObservable<Unit> Add(IMessageHub hub, string listDataContext, JsonObject item)
        => Change(hub, listDataContext, (rows, _) => rows.Add(item.DeepClone()));

    /// <inheritdoc />
    public IObservable<Unit> Remove(IMessageHub hub, string listDataContext, RowContext row)
        => Change(hub, listDataContext, (rows, options) =>
            rows.RemoveAt(NodeBoundRow.Locate(rows, row, editedField: null, options)));

    private static IObservable<Unit> Change(
        IMessageHub hub, string listDataContext, Action<JsonArray, JsonSerializerOptions> change)
    {
        if (LayoutAreaReference.TryParseMeshNodeDataContext(listDataContext) is not { SubPath: { Length: > 0 } list } bound)
            return Observable.Throw<Unit>(new ArgumentException(
                $"'{listDataContext}' does not name an array of a node.", nameof(listDataContext)));
        var options = hub.JsonSerializerOptions;
        return MeshNodeBindingExtensions.UpdateBound(hub, bound.NodePath, bound.BindContent, (root, rootType) =>
            {
                var rows = MeshNodeBindingExtensions.Navigate(root, list) switch
                {
                    JsonArray existing => existing,
                    null => new JsonArray(),
                    var other => throw new InvalidOperationException(
                        $"Cannot change the list '{list}': the node holds a {other.GetValueKind()} there."),
                };
                change(rows, options);
                if (rows.Parent is null)
                    MeshNodeBindingExtensions.SetField(root, list, rows, options.PropertyNamingPolicy, rootType);
            })
            .Take(1)
            .Select(_ => Unit.Default);
    }
}
