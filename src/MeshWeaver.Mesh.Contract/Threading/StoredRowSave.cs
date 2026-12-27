using System.Reactive.Linq;

namespace MeshWeaver.Mesh.Threading;

/// <summary>
/// Says of ONE store write that it saves a node which already exists, so a <see cref="SerialWriteLane"/>
/// can tell it from a write that creates one (MeshWeaver#9684).
///
/// <para><b>Why the lane must know.</b> When a silo stops, a lane may run a queued write although a slow
/// one ahead of it is still executing. A node and its child are two rows, and two saves of rows that both
/// exist need no order between them. A write that CREATES either one does: the child of a parent that is
/// not stored yet waits for it.</para>
///
/// <para><b>How it is carried.</b> As <see cref="StoreWriteTurn"/> is: ambient while the write is
/// subscribed. Whoever knows that the node exists says so (the monotonic write guard, which every node
/// read and write passes). It holds for that path and that write only. Where nobody says it, the lane
/// keeps the strict order.</para>
/// </summary>
public sealed class StoredRowSave
{
    private static readonly AsyncLocal<StoredRowSave?> Ambient = new();

    private readonly string _path;
    private int _over;

    private StoredRowSave(string path) => _path = path;

    /// <summary>Whether the write being subscribed here saves the existing node at <paramref name="path"/>.</summary>
    /// <param name="path">The path the write names, without leading or trailing slashes.</param>
    internal static bool Covers(string path)
        => Ambient.Value is { } save
           && Volatile.Read(ref save._over) == 0
           && string.Equals(save._path, path, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Subscribes <paramref name="write"/> as the save of a node known to exist at <paramref name="path"/>.
    /// Cold. Something that captured the context and writes after this save is over is not covered.
    /// </summary>
    /// <typeparam name="T">The write's result.</typeparam>
    /// <param name="write">The cold store write.</param>
    /// <param name="path">The one path it writes.</param>
    /// <returns>The same write.</returns>
    public static IObservable<T> Of<T>(IObservable<T> write, string path)
        => Observable.Create<T>(observer =>
        {
            var save = new StoredRowSave(path.Trim('/'));
            var previous = Ambient.Value;
            Ambient.Value = save;
            try
            {
                return write.Finally(() => Volatile.Write(ref save._over, 1)).Subscribe(observer);
            }
            finally
            {
                Ambient.Value = previous;
            }
        });
}
