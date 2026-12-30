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
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans.Metadata;
using Orleans.Runtime;
using Orleans.Serialization.Configuration;
using Orleans.TestingHost;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// 🚨 #10454: during a rolling update the router asked replicas of the previous build
/// <see cref="ISiloLocalDeliveryService.HostedAmong"/>, a method that build does not have. Each question
/// failed there with <c>Unable to resolve type alias</c>, at Error. A silo never sends a request the
/// previous build cannot decode (#6189), so a member that did not publish the method is not asked.
/// </summary>
public class AMemberOfThePreviousBuildIsNotAskedTest(ITestOutputHelper output)
{
    private const string PrimarySiloName = "Primary";

    /// <summary>The refusal stays undecided, as before, and nothing undecodable reaches the older silo.</summary>
    [Fact(Timeout = 240_000)]
    public async Task ARefusedAddress_IsNotAskedAboutOnASiloWithoutTheQuestion()
    {
        var ct = TestContext.Current.CancellationToken;
        using var cluster = await Cluster.Deploy(secondIsPrevious: true, output);

        await cluster.VerdictOnARefusedAddress(UnservedAddressVerdict.Undecided, ct);

        cluster.RejectedOnSecond.Should().BeEmpty(
            "the older silo cannot decode the question, so it must not be sent (#10454)");
    }

    /// <summary>Positive control: between two silos of this build the question is asked and answered.</summary>
    [Fact(Timeout = 240_000)]
    public async Task BetweenTwoSilosOfThisBuild_TheQuestionIsAnswered()
    {
        var ct = TestContext.Current.CancellationToken;
        using var cluster = await Cluster.Deploy(secondIsPrevious: false, output);

        await cluster.VerdictOnARefusedAddress(UnservedAddressVerdict.Gone, ct);
    }

    /// <summary>
    /// What an undecodable request costs (the incident, sent past the check): the caller gets an error for
    /// that call, and a call the older silo has, in flight at the same time, is answered.
    /// </summary>
    [Fact(Timeout = 240_000)]
    public async Task AnUndecodableRequest_FailsAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        using var cluster = await Cluster.Deploy(secondIsPrevious: true, output);
        var older = cluster.Second(cluster.First.GetRequiredService<SiloLocalDeliveryClient>());
        var delivery = new MessageDelivery<PingRequest>(new PingRequest(),
            new PostOptions(new Address("silohub", "sender")).WithTarget(new Address("silohub", "nobody")),
            System.Text.Json.JsonSerializerOptions.Default).Package();

        var before = older.DeliverToLocalRoute(delivery);
        var unknown = older.HostedAmong(["silohub/nobody"]);
        var after = older.DeliverToLocalRoute(delivery);

        var refused = await Record.ExceptionAsync(() => unknown.WaitAsync(TestTimeouts.CrossSilo, ct));
        output.WriteLine($"{refused?.GetType()}: {refused?.Message}");
        refused.Should().NotBeNull();
        refused!.ToString().Should().Contain("Unable to resolve type alias", "the older silo answers with its own error");
        (await before.WaitAsync(TestTimeouts.CrossSilo, ct)).Should().BeFalse("the call before it is answered");
        (await after.WaitAsync(TestTimeouts.CrossSilo, ct)).Should().BeFalse("the call after it is answered");
        cluster.RejectedOnSecond.Should().ContainSingle().Which.Should().Contain("Unable to resolve type alias");
    }

    /// <summary>"Primary" is this build. The other silo is this build too, or the one before the question.</summary>
    private sealed class Cluster : IDisposable
    {
        private readonly LogCapture rejected = new("Orleans.Runtime.Messaging.Connection", LogLevel.Error);
        private readonly ReplaySubject<(string Address, UnservedAddressVerdict Verdict)> verdicts = new();
        private OrleansTestClusterHost host = null!;

        public IReadOnlyCollection<string> RejectedOnSecond => rejected.Lines;
        public IServiceProvider First => Services(primary: true);

        public ISiloLocalDeliveryService Second(SiloLocalDeliveryClient client) =>
            client.On(Services(primary: false).GetRequiredService<ILocalSiloDetails>().SiloAddress);

        public static async Task<Cluster> Deploy(bool secondIsPrevious, ITestOutputHelper output)
        {
            var cluster = new Cluster();
            cluster.host = await OrleansTestCluster.DeployAsync(
                builder =>
                {
                    builder.Options.InitialSilosCount = 2;
                    builder.Options.SiloBuilderConfiguratorTypes.Add(typeof(TwoSiloConfigurator).AssemblyQualifiedName!);
                    builder.CreateSiloAsync = async (siloName, configuration) =>
                        await InProcessSiloHandle.CreateAsync(siloName, configuration,
                            hostBuilder => hostBuilder.ConfigureServices(services =>
                            {
                                if (siloName == PrimarySiloName)
                                {
                                    services.AddSingleton(new UnservedAddressAuditOptions
                                    {
                                        Grace = TimeSpan.FromSeconds(1),
                                        RoundInterval = TimeSpan.FromSeconds(1),
                                        MaxOffset = TimeSpan.Zero,
                                        OnVerdict = (address, verdict) => cluster.verdicts.OnNext((address, verdict)),
                                    });
                                    return;
                                }
                                services.AddSingleton<ILoggerProvider>(cluster.rejected);
                                if (!secondIsPrevious)
                                    return;
                                var known = AliasOf(nameof(ISiloLocalDeliveryService.DeliverToLocalRoute));
                                services.PostConfigure<TypeManifestOptions>(o => PreviousGeneration.Strip(
                                    o, alias => alias != known, 2, nameof(ISiloLocalDeliveryService)));
                                services.AddSingleton<IGrainInterfacePropertiesProvider, PublishesNoMethods>();
                            }));
                },
                withClient: false);
            output.WriteLine($"silos: {string.Join(", ", cluster.host.Cluster.Silos.Select(s => s.Name))}");
            return cluster;
        }

        /// <summary>Pushes to an address nobody hosts until the first silo's router reaches the verdict.</summary>
        public async Task VerdictOnARefusedAddress(UnservedAddressVerdict expected, CancellationToken ct)
        {
            var target = new Address(OrleansTestMeshExtensions.SiloHostedStreamRoutedType, $"gone-{Guid.NewGuid():N}");
            var sender = new Address(OrleansTestMeshExtensions.SiloHostedStreamRoutedType, $"pusher-{Guid.NewGuid():N}");
            var router = First.GetRequiredService<IMessageHub>().ServiceProvider.GetRequiredService<IRoutingService>();
            using var pushing = Observable.Interval(TimeSpan.FromMilliseconds(250))
                .Select(_ => router.DeliverMessage(new MessageDelivery<PingRequest>(
                        new PingRequest(), new PostOptions(sender).WithTarget(target),
                        System.Text.Json.JsonSerializerOptions.Default).Package())
                    .Catch<IMessageDelivery, Exception>(_ => Observable.Empty<IMessageDelivery>()))
                .Concat()
                .Subscribe();
            // The later rounds count: the second silo's manifest may arrive after the first.
            await verdicts.Where(v => v.Address == target.ToString() && v.Verdict == expected)
                .Skip(expected == UnservedAddressVerdict.Undecided ? 2 : 0)
                .Should().Within(TestTimeouts.CrossSilo)
                .Emit($"the router concludes {expected} about an address no silo hosts", ct);
        }

        public void Dispose() => OrleansClusterDisposal.DisposeInBackground(host);

        private IServiceProvider Services(bool primary) =>
            ((InProcessSiloHandle)host.Cluster.Silos.Single(s => (s.Name == PrimarySiloName) == primary)).SiloHost.Services;

        /// <summary>The wire alias of a method, read from the invokable Orleans generated for it.</summary>
        private static string AliasOf(string method) =>
            typeof(ISiloLocalDeliveryService).Assembly.GetTypes()
                .Where(t => !t.IsAbstract && typeof(global::Orleans.Serialization.Invocation.IInvokable).IsAssignableFrom(t))
                .Where(t => t.Name.Contains(nameof(ISiloLocalDeliveryService), StringComparison.Ordinal))
                .Single(t => ((global::Orleans.Serialization.Invocation.IInvokable)Activator.CreateInstance(t, nonPublic: true)!)
                    .GetMethodName() == method)
                .GetCustomAttributes(false).OfType<global::Orleans.CompoundTypeAliasAttribute>().Single()
                .Components.OfType<string>().Last();
    }

    /// <summary>The manifest of a build without <see cref="PublishesMethodsAttribute"/>. Runs after it.</summary>
    private sealed class PublishesNoMethods : IGrainInterfacePropertiesProvider
    {
        public void Populate(Type interfaceType, GrainInterfaceType grainInterfaceType, Dictionary<string, string> properties) =>
            properties.Remove(PublishesMethodsAttribute.Key);
    }
}
