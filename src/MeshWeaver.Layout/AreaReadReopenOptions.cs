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

    /// <summary>The largest part of <see cref="MinInterval"/> that is added at random.</summary>
    internal const double MaxSpread = 0.2;

    /// <summary>Where the random part comes from, in [0, 1). A test injects a fixed value.</summary>
    public Func<double> Random { get; init; } = System.Random.Shared.NextDouble;

    /// <summary>
    /// The gap for one area: <see cref="MinInterval"/> plus up to <see cref="MaxSpread"/> of it. One
    /// outage ends the reads of many open areas together; without the random part they would all read
    /// again in the same second. Never shorter than the minimum.
    /// </summary>
    public TimeSpan NextInterval() => MinInterval + MinInterval * (MaxSpread * Random());
}
