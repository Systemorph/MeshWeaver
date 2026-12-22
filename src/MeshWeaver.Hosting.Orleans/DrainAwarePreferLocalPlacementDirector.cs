using MeshWeaver.Mesh;
using Orleans.Metadata;
using Orleans.Runtime;
using Orleans.Runtime.Placement;

namespace MeshWeaver.Hosting.Orleans;

/// <summary>
/// Orleans' prefer-local placement, except that a DRAINING silo no longer places new per-node hubs on
/// itself (#9479). A pod in its preStop drain stays <c>Active</c> in membership for the whole grace
/// period, and every hub on it — a live circuit, a subscription — keeps asking for nodes. Prefer-local
/// put each of those activations on the leaving pod, so a node first opened during a roll was served by
/// the outgoing build until that pod stopped, and a recycle could land there again.
///
/// <para>Only <see cref="MessageHubGrain"/> is affected. A <c>PodHubGrain</c> and a
/// <c>SiloDrainNoticeGrain</c> are bound to the process they run in and must stay local. Activations
/// that already exist are not moved, and with no other silo to go to the hub is placed here as before.
/// The target is the one a draining singleton is handed to (<see cref="DrainHandOffTarget"/>): a
/// silo of the replacement build, the same one from every process.</para>
///
/// <para>🚨 <b>Placement alone does not cover it.</b> Orleans asks a director only for a message that names
/// no silo. A message addressed to the draining silo from a stale directory entry creates the missing
/// activation there without a placement, so <see cref="MessageHubGrain.OnActivateAsync"/> applies the same
/// rule to the activation itself.</para>
///
/// <para>🚨 <b>A director, never a placement filter.</b> A filter is a property of the grain type in the
/// cluster manifest, and a silo resolves those properties from ANY silo's manifest and caches the answer
/// for its lifetime. During a roll a silo of the previous build could therefore read a filter it has no
/// implementation for and fail every per-node placement, and a new silo could read the old manifest and
/// never apply the filter. A director is chosen by this process alone.</para>
/// </summary>
/// <param name="drain">This process's drain signal.</param>
/// <param name="roster">The peers known to be draining.</param>
/// <param name="manifests">The cluster manifest, which names each silo's build.</param>
/// <param name="grainTypes">Resolves the grain type of <see cref="MessageHubGrain"/>.</param>
internal sealed class DrainAwarePreferLocalPlacementDirector(
    HostDrainSignal drain,
    ClusterDrainRoster roster,
    IClusterManifestProvider manifests,
    GrainTypeResolver grainTypes) : IPlacementDirector
{
    private readonly GrainType messageHub = grainTypes.GetGrainType(typeof(MessageHubGrain));

    /// <inheritdoc />
    public Task<SiloAddress> OnAddActivation(
        PlacementStrategy strategy, PlacementTarget target, IPlacementContext context)
    {
        var compatible = context.GetCompatibleSilos(target);
        // A hint names a silo on purpose — the drain hand-off sets one — so it always wins.
        if (IPlacementDirector.GetPlacementHint(target.RequestContextData, compatible) is { } hinted)
            return Task.FromResult(hinted);

        var localServes = context.LocalSiloStatus == SiloStatus.Active && compatible.Contains(context.LocalSilo);
        var movable = target.GrainIdentity.Type.Equals(messageHub);
        if (localServes && !(movable && drain.Begun))
            return Task.FromResult(context.LocalSilo);

        if (movable)
        {
            var draining = roster.Current;
            var staying = compatible.Where(silo =>
                !draining.Contains(silo) && !(drain.Begun && silo.Equals(context.LocalSilo)));
            var manifest = manifests.Current;
            if (DrainHandOffTarget.Choose(target.GrainIdentity.Key.ToString(), staying,
                    silo => PlatformBuildGrainPropertyAttribute.BuildOf(manifest, silo, messageHub)) is { } survivor)
                return Task.FromResult(survivor);
        }

        return Task.FromResult(localServes
            ? context.LocalSilo
            : compatible[Random.Shared.Next(compatible.Length)]);
    }
}
