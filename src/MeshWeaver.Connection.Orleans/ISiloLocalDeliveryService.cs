using MeshWeaver.Messaging;
using Orleans.Services;

namespace MeshWeaver.Connection.Orleans;

/// <summary>
/// Hands a delivery to a hub hosted on ONE NAMED SILO through that silo's local route table,
/// without asking the grain directory where the hub lives (#7842).
///
/// <para><b>Why it exists.</b> A pod-process hub is reachable from another silo only through its
/// <see cref="IPodHubGrain"/> registration in the grain directory. When that registration is missing
/// — a claim not landed yet, or an entry the directory lost while a silo left — the router finds
/// no owner, and a REPLY to that hub is refused. The router used to tell only the REPLIER, which has
/// nothing to retry, while the hub that asked waited out its whole request budget in silence.
/// This service is the carrier that tells the asker anyway: the router does not know which silo
/// hosts the asker, so it asks every member silo, and the one whose local route table holds the
/// address hands the <see cref="DeliveryFailure"/> over.</para>
///
/// <para><b>Why an Orleans grain SERVICE and not a grain.</b> A grain service is a per-silo system
/// target: it exists from silo start to silo termination, is addressed by the silo itself (never
/// through the grain directory) and needs no placement. A grain keyed by the silo would need a new
/// activation, and Orleans places none on a silo that is <c>ShuttingDown</c> — while its activations
/// are already being deactivated, so a draining asker, the very case #7842 is about, could not be
/// reached. Orleans stops grain services first on a graceful stop, but <c>Stop()</c> only flips their
/// status; the system target keeps answering calls until the silo's message centre goes down, which
/// is after every grain on it has been deactivated.</para>
///
/// <para>🚨 A method added here is unknown to the previous build during a rolling update. Call it only
/// through <c>SiloLocalDeliveryClient.OnIfItHas</c>, which leaves a silo without it alone (#10454).</para>
///
/// <para>Full reference: <c>Doc/Architecture/PodHubClaimReassertion</c>, section #7842.</para>
/// </summary>
[PublishesMethods]
public interface ISiloLocalDeliveryService : IGrainService
{
    /// <summary>
    /// Delivers <paramref name="delivery"/> to its target's host through THIS silo's local route
    /// table, if — and only if — this silo hosts the target.
    /// </summary>
    /// <param name="delivery">The delivery to hand over. Its target's host address is looked up.</param>
    /// <returns>
    /// <c>true</c> when the delivery was handed to a local route on this silo; <c>false</c> when this
    /// silo hosts no route for the target.
    /// </returns>
    Task<bool> DeliverToLocalRoute(IMessageDelivery delivery);

    /// <summary>
    /// Which of the given pod-hub addresses this silo hosts, read from its local route table (#10443).
    /// The table is the authority: a registration enters it before it claims anything. A silo whose
    /// route table is not available yet FAILS the call; it never answers "none", because the asker
    /// ends subscriptions on that answer.
    /// </summary>
    /// <param name="addressPaths">The addresses, as paths.</param>
    /// <returns>The addresses of <paramref name="addressPaths"/> this silo hosts.</returns>
    Task<string[]> HostedAmong(string[] addressPaths);

    /// <summary>
    /// Makes this silo assert its claim again on those of the given addresses it hosts (#10443): a
    /// router found that the directory does not lead to them. It restores a lost directory entry and
    /// never takes an address from another host: the claim reaches whatever activation the directory
    /// names, and only an activation on a silo that does NOT host the address steps aside for it.
    /// </summary>
    /// <param name="addressPaths">The addresses, as paths.</param>
    /// <returns>Completes when the claims have been told to assert themselves.</returns>
    Task ReassertClaims(string[] addressPaths);
}
