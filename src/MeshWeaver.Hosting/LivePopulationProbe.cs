using System.Diagnostics.Metrics;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Hosting;

/// <summary>
/// Reads what the heartbeat publishes about the mesh's live population: hubs, and Orleans activations
/// where the process hosts a silo.
///
/// <para>The activation count comes from Orleans' own observable gauge, read through a
/// <see cref="MeterListener"/>. This assembly therefore needs no Orleans reference, and a host without a
/// silo publishes no such instrument, which reads as "not available" rather than as zero.</para>
///
/// <para>🚨 Owned by the heartbeat thread and never throws: a population that cannot be read costs the
/// line those fields, never the line itself (<see cref="ProcessLivenessHeartbeatService"/>).</para>
/// </summary>
internal sealed class LivePopulationProbe : IDisposable
{
    /// <summary>Orleans' meter.</summary>
    internal const string OrleansMeterName = "Microsoft.Orleans";

    /// <summary>Orleans' observable count of the activations in this process' catalog.</summary>
    internal const string ActivationsInstrumentName = "orleans-catalog-activations";

    private readonly IServiceProvider services;
    private readonly ILogger logger;
    private readonly MeterListener listener;
    private IMessageHub? root;
    private long? activations;
    private bool faultReported;

    /// <summary>Starts listening for the activation gauge; the mesh hub is resolved on the first read.</summary>
    /// <param name="services">The host's services.</param>
    /// <param name="logger">Where a population that cannot be read is reported, once.</param>
    public LivePopulationProbe(IServiceProvider services, ILogger logger)
    {
        this.services = services;
        this.logger = logger;
        listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                // Observable only: it is measured inside RecordObservableInstruments below, on the
                // heartbeat thread. A pushed counter would arrive on any thread and add deltas, so it
                // could not be read this way; the field would then be absent, never wrong.
                if (instrument.IsObservable
                    && instrument.Meter.Name == OrleansMeterName && instrument.Name == ActivationsInstrumentName)
                    l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<int>((_, value, _, _) => Add(value));
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Add(value));
        listener.Start();
    }

    /// <summary>The sample with the population added. A part that cannot be read stays null.</summary>
    /// <param name="sample">The runtime's half of the tick.</param>
    /// <returns>The completed sample.</returns>
    public ProcessLivenessSample Complete(ProcessLivenessSample sample)
    {
        try
        {
            root ??= services.GetService<IMessageHub>();
            var hubs = root is null || root.RunLevel == MessageHubRunLevel.Dead
                ? null
                : LiveHubCounts.Of(root, IsNodeHub);
            activations = null;
            listener.RecordObservableInstruments();
            return sample with
            {
                NodeHubs = hubs?.NodeHubs,
                OtherHubs = hubs?.OtherHubs,
                Activations = activations
            };
        }
        catch (Exception exception)
        {
            if (!faultReported)
                logger.LogWarning(exception,
                    "[LIVENESS] the live hub population could not be read; ticks it fails on carry no hub "
                    + "counts. Reported once.");
            faultReported = true;
            return sample;
        }
    }

    /// <summary>
    /// A hub is a node's activation exactly when the activation funnel stamped its NodeType on it. Both
    /// hosts go through that funnel, so the marker needs no list of address kinds to keep up to date.
    /// </summary>
    internal static bool IsNodeHub(IMessageHub hub) => hub.Configuration.Get<NodeTypePathHolder>() is not null;

    private void Add(long value) => activations = (activations ?? 0) + value;

    /// <inheritdoc />
    public void Dispose() => listener.Dispose();
}
