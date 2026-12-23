using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Connection.Orleans;
using MeshWeaver.Fixture;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Hosting;
using Orleans.Runtime;
using Orleans.Runtime.Placement;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// #9152 on a REAL silo stop: a message is waiting for its target to be placed when the silo stops.
/// Orleans gives the placement up and logs <c>Failed to address message</c>.
///
/// <para><see cref="ShutdownPlacementLogLevelTest"/> hands the filter an exception of its own making, and
/// the first version of that filter was green there while it never matched a stop: it looked for a
/// cancellation, and Orleans throws a <see cref="SiloUnavailableException"/>. This case takes the
/// exception from Orleans itself, so a change of its type or wording is seen here.</para>
/// </summary>
public class APlacementRefusedByTheStoppingSiloTest(
    APlacementRefusedByTheStoppingSiloTest.Cluster mesh, ITestOutputHelper output)
    : IClassFixture<APlacementRefusedByTheStoppingSiloTest.Cluster>
{
    private const string HeldGrain = "held-placement/node";

    [Fact(Timeout = 240_000)]
    public async Task IsLoggedAtWarning_AndToldToTheCallerAsRetryable()
    {
        var ct = TestContext.Current.CancellationToken;
        const int leaving = 1;
        var held = mesh.Silo(leaving).GetRequiredService<HeldPlacement>();
        var records = mesh.Silo(leaving).GetRequiredService<AddressingRecords>();

        var call = mesh.Silo(leaving).GetRequiredService<IGrainFactory>()
            .GetGrain<IMessageHubGrain>(HeldGrain)
            .DeliverMessage(new MessageDelivery<PingRequest>(new Address("client", "one"), new Address(HeldGrain),
                new PingRequest(), mesh.Hub(leaving).JsonSerializerOptions));
        await held.Reached.Should().Within(TestTimeouts.Convergence).Emit("the message waits for its placement", ct);

        await mesh.Drain(leaving).WaitAsync(ct);

        var outcome = await Record.ExceptionAsync(() => call.WaitAsync(TestTimeouts.Convergence, ct));
        output.WriteLine($"caller: {outcome?.GetType().Name}: {outcome?.Message}");
        foreach (var record in records.All)
            output.WriteLine($"record: {record.Level}: {record.Exception?.GetType().Name}: {record.Exception?.Message}");

        // The caller is told, rather than left to wait out its response timeout.
        var refusal = Assert.IsType<SiloUnavailableException>(outcome);
        OrleansRoutingService.IsResendableDeliveryFailure(refusal).Should().BeTrue(
            "the router resolves the target again and sends again on this answer");
        RoutingGrain.IsShutdownShaped(refusal).Should().BeTrue(
            "and a sender whose retries run out is told ShuttingDown, never a permanent failure");

        records.All.Should().NotBeEmpty("Orleans logs the refusal — without it the level below proves nothing");
        records.All.Select(r => r.Level).Distinct().Should().Equal(
            [LogLevel.Warning], "a silo's own stop is lifecycle, not a delivery fault");
    }

    /// <summary>Its own cluster: the case stops a silo.</summary>
    public class Cluster : FaultInjectionCluster
    {
        /// <inheritdoc />
        protected override Type SiloConfiguratorType => typeof(Configurator);
    }

    /// <inheritdoc />
    public class Configurator : FaultInjectionSiloConfigurator
    {
        /// <inheritdoc />
        public override void Configure(ISiloBuilder siloBuilder)
        {
            base.Configure(siloBuilder);
            siloBuilder.Services.AddSingleton<AddressingRecords>();
            siloBuilder.Services.AddSingleton<ILoggerProvider>(sp => sp.GetRequiredService<AddressingRecords>());
            siloBuilder.Services.AddSingleton<HeldPlacement>();
            // A node's grain prefers its caller's silo; the last registration for a strategy wins.
            siloBuilder.Services.AddKeyedSingleton<IPlacementDirector>(
                typeof(PreferLocalPlacement), (sp, _) => sp.GetRequiredService<HeldPlacement>());
        }
    }

    /// <summary>The mesh's own placement, except that it never answers for <see cref="HeldGrain"/>.</summary>
    public sealed class HeldPlacement(IServiceProvider services) : IPlacementDirector
    {
        private readonly IPlacementDirector inner =
            ActivatorUtilities.CreateInstance<DrainAwarePreferLocalPlacementDirector>(services);
        private readonly AsyncSubject<Unit> reached = new();

        /// <summary>Emits once the held grain's placement has been asked for.</summary>
        public IObservable<Unit> Reached => reached.AsObservable();

        /// <inheritdoc />
        public Task<SiloAddress> OnAddActivation(
            PlacementStrategy strategy, PlacementTarget target, IPlacementContext context)
        {
            if (target.GrainIdentity.Key.ToString() != HeldGrain)
                return inner.OnAddActivation(strategy, target, context);
            reached.OnNext(Unit.Default);
            reached.OnCompleted();
            return new TaskCompletionSource<SiloAddress>().Task;
        }
    }

    /// <summary>Every "Failed to address message" record of one silo.</summary>
    public sealed class AddressingRecords : ILoggerProvider
    {
        private readonly List<(LogLevel Level, Exception? Exception)> records = [];

        /// <summary>The records so far.</summary>
        public IReadOnlyList<(LogLevel Level, Exception? Exception)> All
        {
            get { lock (records) return [.. records]; }
        }

        ILogger ILoggerProvider.CreateLogger(string categoryName) =>
            categoryName == ShutdownPlacementLogLevel.MessagingCategory
                ? new Sink(this)
                : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        void IDisposable.Dispose() { }

        private sealed class Sink(AddressingRecords owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (eventId.Id != ShutdownPlacementLogLevel.FailedToAddressMessage)
                    return;
                lock (owner.records) owner.records.Add((logLevel, exception));
            }
        }
    }
}
