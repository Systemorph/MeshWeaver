namespace MeshWeaver.Mesh.Services;

/// <summary>
/// A child listing (<see cref="IStorageAdapter.ListChildPaths"/>) that at least one storage provider
/// could not answer (MeshWeaver#9995). What the parent holds is UNKNOWN, not empty.
///
/// <para><b>Why it exists.</b> The production composite folds every provider's answer into one
/// union. A provider that faulted used to contribute an empty listing, so "could not be read" and
/// "there is nothing here" reached every caller as the same answer, without a log line. Callers that
/// decide on the ABSENCE of children (is this partition gone, does it carry any grant, was this
/// package ever installed) could then decide on a fault.</para>
///
/// <para>The rows the OTHER providers did return travel on the exception. A caller that can use an
/// incomplete listing and say so (the query walk marks its frame incomplete) takes them from here;
/// every other caller treats the listing as failed.</para>
/// </summary>
public sealed class ChildListingIncompleteException : InvalidOperationException
{
    /// <summary>Creates the fault for a listing of <paramref name="parentPath"/> that <paramref name="provider"/> did not answer.</summary>
    /// <param name="parentPath">The parent whose children were being listed (null or empty for the root level).</param>
    /// <param name="provider">The first provider that gave no answer.</param>
    /// <param name="nodePaths">Node paths the answering providers returned.</param>
    /// <param name="directoryPaths">Directory paths the answering providers returned.</param>
    /// <param name="innerException">The fault of <paramref name="provider"/>.</param>
    public ChildListingIncompleteException(
        string? parentPath, string provider,
        IReadOnlyCollection<string> nodePaths, IReadOnlyCollection<string> directoryPaths,
        Exception innerException)
        : base($"The child listing of '{parentPath}' is incomplete: {provider} gave no answer "
            + $"({innerException.GetType().Name}: {innerException.Message}). "
            + "What that provider holds there is UNKNOWN, not empty.", innerException)
    {
        ParentPath = parentPath;
        Provider = provider;
        NodePaths = nodePaths;
        DirectoryPaths = directoryPaths;
    }

    /// <summary>The parent whose children were being listed (null or empty for the root level).</summary>
    public string? ParentPath { get; }

    /// <summary>The first provider that gave no answer.</summary>
    public string Provider { get; }

    /// <summary>Node paths the answering providers returned. Incomplete by definition.</summary>
    public IReadOnlyCollection<string> NodePaths { get; }

    /// <summary>Directory paths the answering providers returned. Incomplete by definition.</summary>
    public IReadOnlyCollection<string> DirectoryPaths { get; }
}
