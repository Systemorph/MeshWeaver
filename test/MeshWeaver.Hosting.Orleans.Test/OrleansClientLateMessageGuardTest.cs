using System.Collections;
using System.Reflection;
using MeshWeaver.Fixture;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// A request for a client-side observer that is dispatched after the Orleans client disposed itself
/// must not escape onto the pool thread (MeshWeaver#9225) — see <see cref="OrleansClientLateMessageGuard"/>.
///
/// <para>The test drives Orleans' OWN dispatch path on a real cluster: it stops the client host
/// gracefully (which, in Orleans 10.4.2, ends by disposing the runtime client), then hands the client
/// message center's dispatch delegate an observer REQUEST — exactly what a connection work item that
/// was queued before the close does when the pool finally runs it. The positive control shows the
/// unguarded delegate throwing the #9225 exception; the guarded one drops and counts it. Called
/// synchronously on the test thread, so the unguarded throw cannot take the host down here.</para>
/// </summary>
public class OrleansClientLateMessageGuardTest(ITestOutputHelper output)
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    [Fact(Timeout = 120_000)]
    public async Task ALateObserverRequest_IntoADisposedClient_IsDroppedNotThrown()
    {
        var ct = TestContext.Current.CancellationToken;
        var host = await OrleansTestCluster.DeployAsync(builder => builder.Options.InitialSilosCount = 1);
        try
        {
            var clientHost = host.ClientHost ?? throw new InvalidOperationException("the cluster deployed no client host");
            var runtimeClient = clientHost.Services.GetService(OrleansClientLateMessageGuard.RuntimeClientType)
                                ?? throw new InvalidOperationException("the client host registers no OutsideRuntimeClient");
            var center = OrleansClientLateMessageGuard.MessageCenterProperty.GetValue(runtimeClient)
                         ?? throw new InvalidOperationException("the started client has no message center");
            var late = ObserverRequest(runtimeClient);

            // The graceful stop: observer admission closes, connections close, the runtime client disposes.
            await clientHost.StopAsync(ct);
            Assert.True((bool)RuntimeClientField(runtimeClient, "disposed").GetValue(runtimeClient)!,
                "PRECONDITION: the graceful client stop leaves Orleans' runtime client disposed");

            // POSITIVE CONTROL — Orleans' own dispatch throws exactly #9225's exception.
            var unguarded = (Delegate)OrleansClientLateMessageGuard.HandlerField.GetValue(center)!;
            var thrown = Assert.Throws<TargetInvocationException>(() => unguarded.DynamicInvoke(late)).InnerException;
            var disposed = Assert.IsType<ObjectDisposedException>(thrown);
            Assert.Equal(OrleansClientLateMessageGuard.DisposedClientName, disposed.ObjectName);
            output.WriteLine($"unguarded: {disposed.GetType().Name} '{disposed.ObjectName}'");

            // The guard, installed the way every cluster teardown installs it.
            OrleansClientLateMessageGuard.Install(clientHost.Services);
            OrleansClientLateMessageGuard.Install(clientHost.Services); // idempotent: never double-wrapped
            var guarded = (Delegate)OrleansClientLateMessageGuard.HandlerField.GetValue(center)!;
            Assert.NotSame(unguarded, guarded);

            // The proof is that this call RETURNS where the unguarded one threw. The process-wide count
            // is only a lower bound: other classes' teardowns install the same guard and may drop
            // concurrently, so an exact delta would be a flake.
            var before = OrleansClientLateMessageGuard.Dropped;
            guarded.DynamicInvoke(late);
            Assert.True(OrleansClientLateMessageGuard.Dropped >= before + 1, "the guarded dispatch dropped and counted the late request");
        }
        finally
        {
            OrleansClusterDisposal.DisposeInBackground(host);
        }
    }

    [Fact]
    public void TheGuard_DropsOnlyTheDisposedClient_AndPassesEverythingElseThrough()
    {
        // Counted per wrapper, never by a delta of the process-wide count other teardowns also move.
        var dropped = 0;
        void Count() => dropped++;
        OrleansClientLateMessageGuard.Wrap<string>(_ => throw new ObjectDisposedException(OrleansClientLateMessageGuard.DisposedClientName), Count)("m");
        Assert.Equal(1, dropped);

        var other = Assert.Throws<ObjectDisposedException>(() =>
            OrleansClientLateMessageGuard.Wrap<string>(_ => throw new ObjectDisposedException("SomethingElse"), Count)("m"));
        Assert.Equal("SomethingElse", other.ObjectName);
        Assert.Throws<InvalidOperationException>(() =>
            OrleansClientLateMessageGuard.Wrap<string>(_ => throw new InvalidOperationException("a real defect"), Count)("m"));

        var seen = new List<string>();
        OrleansClientLateMessageGuard.Wrap<string>(seen.Add, Count)("delivered");
        Assert.Equal(["delivered"], seen);
        Assert.Equal(1, dropped);
    }

    /// <summary>
    /// A REQUEST addressed to an observer the client registered when it started (its gateway
    /// observer) — the shape <c>InvokableObjectManager</c> answers with <c>RejectMessage</c> once
    /// observer admission is closed.
    /// </summary>
    private static object ObserverRequest(object runtimeClient)
    {
        var manager = RuntimeClientField(runtimeClient, "localObjects").GetValue(runtimeClient)
                      ?? throw new InvalidOperationException("the runtime client has no observer manager");
        var registry = (IDictionary)(manager.GetType().GetField("localObjects", Instance)?.GetValue(manager)
                       ?? throw new InvalidOperationException("Orleans internals moved: InvokableObjectManager.localObjects"));
        var observerId = registry.Keys.Cast<object>().FirstOrDefault()
                         ?? throw new InvalidOperationException("the started client registered no local observer");
        var grainId = (observerId.GetType().GetField("GrainId", Instance)
                       ?? throw new InvalidOperationException("Orleans internals moved: ObserverGrainId.GrainId")).GetValue(observerId);

        var messageType = OrleansClientLateMessageGuard.HandlerField.FieldType.GetGenericArguments()[0];
        var message = Activator.CreateInstance(messageType, nonPublic: true)!;
        var direction = messageType.GetProperty("Direction", Instance)!;
        direction.SetValue(message, Enum.Parse(direction.PropertyType, "Request"));
        messageType.GetProperty("TargetGrain", Instance)!.SetValue(message, grainId);
        return message;
    }

    private static FieldInfo RuntimeClientField(object runtimeClient, string name)
        => runtimeClient.GetType().GetField(name, Instance)
           ?? throw new InvalidOperationException($"Orleans internals moved: OutsideRuntimeClient.{name}");
}
