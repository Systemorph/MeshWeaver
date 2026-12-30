using System.Collections.Immutable;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// Which installed packages this process has already searched for types an earlier version left behind
/// (MeshWeaver#10356), each at the content it had then. In memory on purpose: a new platform build is a new
/// process, and that is when the question is due again.
/// </summary>
internal sealed class LeftoverTypeSearches
{
    private ImmutableHashSet<(string Package, string? Content)> done = [];

    /// <summary>Whether the search for this package at this content got an answer.</summary>
    /// <param name="package">The package id.</param>
    /// <param name="content">The package's content hash.</param>
    public bool IsDone(string package, string? content) => done.Contains((package, content));

    /// <summary>Records that the search got an answer.</summary>
    /// <param name="package">The package id.</param>
    /// <param name="content">The package's content hash.</param>
    public void Done(string package, string? content) =>
        ImmutableInterlocked.Update(ref done, (set, entry) => set.Add(entry), (package, content));
}
