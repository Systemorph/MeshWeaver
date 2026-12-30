namespace MeshWeaver.Layout;

/// <summary>
/// The pacing of an area's re-render after one of its reads gave up on an unreachable owner (#10488).
/// A host that registers none gets <see cref="AreaStreamReopen.DefaultMinReopenInterval"/>.
/// </summary>
/// <param name="MinInterval">The minimum gap between two opens of the same area; must be positive.</param>
internal sealed record AreaReadReopenOptions(TimeSpan MinInterval)
{
    /// <summary>The production pacing.</summary>
    public static readonly AreaReadReopenOptions Default = new(AreaStreamReopen.DefaultMinReopenInterval);
}
