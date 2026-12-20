using System.Reflection;
using System.Runtime.CompilerServices;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// Keeps a message that reaches an Orleans client AFTER that client was disposed from crashing the
/// test host (MeshWeaver#9225).
///
/// <para><b>The defect is Orleans' (10.4.2), and it is fatal, not noisy.</b> A connection reads a
/// message and queues its dispatch to the thread pool (<c>Connection.MessageHandler.Execute</c> →
/// <c>ClientMessageCenter.DispatchLocalMessage</c> → <c>OutsideRuntimeClient.HandleMessage</c>). When
/// the message is a REQUEST for a client-side observer and the client is shutting down, the observer
/// manager rejects it (<c>InvokableObjectManager.RejectMessage</c>) by sending a response — and
/// <c>OutsideRuntimeClient.SendResponse</c> begins with <c>ThrowIfDisposed()</c>. Nothing on that
/// path catches, so the <see cref="ObjectDisposedException"/> (<c>Object name: 'OutsideRuntimeClient'</c>)
/// is unhandled on a pool thread: xunit's <see cref="AppDomain.UnhandledException"/> hook prints it
/// as <c>[FATAL ERROR]</c> and the process exits 2 after every test passed.</para>
///
/// <para><b>Why ordering cannot close it.</b> The graceful client stop (<c>ClusterClient.StopAsync</c>)
/// closes the connections and then DISPOSES the runtime client itself (<c>StopAsync</c> ends in
/// <c>ConstructorReset()</c> → <c>Dispose()</c>), so <see cref="OrleansClusterDisposal"/>'s
/// client-first order already holds. But a dispatch queued to the pool BEFORE the close runs whenever
/// the pool gets to it — under the load where #9225 occurred the silo watchdog logged a 5 min 39 s
/// stall — and by then the client is disposed. No order of stop calls reaches a work item that is
/// already queued.</para>
///
/// <para><b>What this does.</b> Wraps the client message center's dispatch delegate, once, so that
/// exactly that exception — an <see cref="ObjectDisposedException"/> naming
/// <c>OutsideRuntimeClient</c> — is dropped and counted (<see cref="Dropped"/>), with one
/// <c>[OrleansLateClientMessage]</c> line on stderr so the occurrence stays countable in CI logs.
/// Every other exception propagates unchanged. The message itself is lost, which is what Orleans
/// meant to do with it anyway: the client was refusing it because it is going away.</para>
///
/// <para>🚨 It reaches Orleans INTERNALS by reflection (the type <c>Orleans.OutsideRuntimeClient</c>,
/// its <c>MessageCenter</c> property, the center's <c>messageHandler</c> field). If an Orleans upgrade
/// renames any of them, <see cref="Install"/> THROWS rather than silently guarding nothing, and
/// <c>OrleansClientLateMessageGuardTest</c> goes red with it.</para>
/// </summary>
internal static class OrleansClientLateMessageGuard
{
    /// <summary>The <see cref="ObjectDisposedException.ObjectName"/> Orleans' client throws once disposed.</summary>
    internal const string DisposedClientName = "OutsideRuntimeClient";

    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    /// <summary><c>Orleans.OutsideRuntimeClient</c> — internal to Orleans.Core.</summary>
    internal static readonly Type RuntimeClientType =
        typeof(global::Orleans.IClusterClient).Assembly.GetType("Orleans.OutsideRuntimeClient", throwOnError: true)!;

    /// <summary><c>OutsideRuntimeClient.MessageCenter</c> (a <c>ClientMessageCenter</c>, null until started).</summary>
    internal static readonly PropertyInfo MessageCenterProperty =
        RuntimeClientType.GetProperty("MessageCenter", Instance)
        ?? throw Moved("OutsideRuntimeClient.MessageCenter");

    /// <summary>The message center's dispatch delegate, an <c>Action&lt;Message&gt;</c>.</summary>
    internal static readonly FieldInfo HandlerField =
        MessageCenterProperty.PropertyType.GetField("messageHandler", Instance)
        ?? throw Moved("ClientMessageCenter.messageHandler");

    private static readonly MethodInfo WrapDefinition =
        typeof(OrleansClientLateMessageGuard).GetMethod(nameof(Wrap), BindingFlags.Static | BindingFlags.NonPublic)!;

    /// <summary>Message centers already guarded — so a second <see cref="Install"/> never double-wraps.</summary>
    private static readonly ConditionalWeakTable<object, object> Guarded = new();

    private static int dropped;

    /// <summary>How many late messages into a disposed client this process has dropped.</summary>
    internal static int Dropped => Volatile.Read(ref dropped);

    /// <summary>
    /// Guards the Orleans client whose services are <paramref name="clientServices"/>. A no-op for a
    /// null provider, a provider with no Orleans client, and a client that was never started (it has
    /// no message center, so nothing can be dispatched into it). Idempotent.
    /// </summary>
    /// <param name="clientServices">The Orleans client host's service provider.</param>
    internal static void Install(IServiceProvider? clientServices)
    {
        if (clientServices?.GetService(RuntimeClientType) is not { } runtimeClient)
            return;
        if (MessageCenterProperty.GetValue(runtimeClient) is not { } center)
            return;
        lock (Guarded)
        {
            if (Guarded.TryGetValue(center, out _))
                return;
            if (HandlerField.GetValue(center) is not Delegate handler)
                return;
            var messageType = HandlerField.FieldType.GetGenericArguments()[0];
            HandlerField.SetValue(center, WrapDefinition.MakeGenericMethod(messageType).Invoke(null, [handler, null]));
            Guarded.Add(center, center);
        }
    }

    /// <summary>
    /// <paramref name="inner"/>, except that a dispatch into the disposed client is dropped and
    /// counted instead of escaping onto the pool thread. Generic because Orleans' <c>Message</c> is internal.
    /// </summary>
    /// <param name="inner">The dispatch delegate being guarded.</param>
    /// <param name="onDropped">Called once per dropped message, beside the process-wide <see cref="Dropped"/>
    /// (which every concurrently tearing-down cluster also moves) — so a test can count its own wrapper.</param>
    internal static Action<TMessage> Wrap<TMessage>(Action<TMessage> inner, Action? onDropped = null) => message =>
    {
        try
        {
            inner(message);
        }
        catch (ObjectDisposedException ex) when (ex.ObjectName == DisposedClientName)
        {
            onDropped?.Invoke();
            var n = Interlocked.Increment(ref dropped);
            Console.Error.WriteLine(
                $"[OrleansLateClientMessage] dropped a message dispatched into a disposed Orleans client "
                + $"(MeshWeaver#9225; {n} this process): {message}");
        }
    };

    private static InvalidOperationException Moved(string member) => new(
        $"Orleans internals moved: '{member}' was not found in {typeof(global::Orleans.IClusterClient).Assembly.GetName()}. "
        + "OrleansClientLateMessageGuard (MeshWeaver#9225) can no longer guard a late message into a disposed client — "
        + "re-read the Orleans client's dispatch path and update the guard, or delete it if Orleans now catches there.");
}
