using Orleans.Runtime;

namespace MeshWeaver.Connection.Orleans;

/// <summary>
/// Asks the cluster's grain directory itself which silo holds a grain's entry (#10488). Orleans' public
/// lookup answers from this silo's cache first, and a stale cache is what hides a lost entry from its
/// owner. Registered on a silo only; a client has no directory.
/// </summary>
internal interface IPodHubDirectory
{
    /// <summary>The silo the directory names for <paramref name="grain"/>; <c>null</c> when it has no entry.</summary>
    /// <param name="grain">The grain to look up.</param>
    /// <returns>Emits once, or errors when the directory could not be asked.</returns>
    IObservable<SiloAddress?> HolderOf(GrainId grain);
}
