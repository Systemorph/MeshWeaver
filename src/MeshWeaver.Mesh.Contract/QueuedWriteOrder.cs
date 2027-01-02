namespace MeshWeaver.Mesh;

/// <summary>
/// Where one write stands among the other writes of the same node in the same queue (MeshWeaver#9206).
/// The queue goes on to the next write when the owner has not answered in time, so an earlier write can
/// still be repeated, or fail, after a later one was applied.
/// </summary>
/// <param name="Overtaken">True once a later write of the queue has started.</param>
/// <param name="EarlierWrites">The writes that started before this one and had no verdict yet: emits once,
/// <c>true</c> when all of them succeeded. <c>null</c> when there was none.</param>
/// <param name="RequestedAt">When the caller asked for the write; its wait for others counts from here.</param>
internal sealed record QueuedWriteOrder(
    Func<bool> Overtaken, IObservable<bool>? EarlierWrites, DateTimeOffset RequestedAt)
{
    /// <summary>The queue runs this write again after a conflict.</summary>
    public bool IsRepeat { get; init; }

    /// <summary>
    /// The version the owner gave to the base this write is handed. That base keeps the version its writer
    /// started from, one behind the owner's, because it is compared with the mirror.
    /// </summary>
    public long? HandedBaseVersion { get; init; }

    /// <summary>Told the version the owner gave to this write, before its state is handed on.</summary>
    public Action<long?>? Committed { get; init; }

    /// <summary>
    /// An earlier write this one relied on failed: the owner confirms that nothing is left to change,
    /// even when this process sees no difference.
    /// </summary>
    public bool AskOwner { get; init; }
}
