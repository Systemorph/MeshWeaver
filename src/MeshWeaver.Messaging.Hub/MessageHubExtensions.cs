using System.Collections.Immutable;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Text.Json;
using System.Text.Json.Nodes;
using MeshWeaver.Domain;
using MeshWeaver.Messaging.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace MeshWeaver.Messaging;

/// <summary>
/// Convenience extensions over <see cref="IMessageHub"/>,
/// <see cref="IServiceProvider"/>, and addresses — hub construction, typed
/// response observation, route and type-registry access, and address parsing.
/// </summary>
public static class MessageHubExtensions
{
    /// <summary>
    /// Renders the request-fate trail the hub tree recorded for <paramref name="messageId"/> — every
    /// stage a request passed through (AWAITING → ROUTED → DEFERRED / HANDLER_EXIT / RESPONSE_POSTED …)
    /// with the hub and the elapsed time of each, and a one-line verdict on where it stopped.
    ///
    /// <para>For the DIAGNOSTIC that answers "the owner produced no terminal": it names whether the
    /// request was ever received by the owner, parked behind an init gate, handled without a reply,
    /// or answered to a hub nobody was awaiting on. Trails survive the requester's own timeout for a
    /// bounded while, so a late verdict watcher can still read the owner's side of the story.
    /// Never throws; a hub without a ledger answers a sentence saying so.</para>
    /// </summary>
    /// <param name="hub">Any hub of the tree that posted the request.</param>
    /// <param name="messageId">The request delivery's id.</param>
    /// <returns>One greppable line: the stages joined by <c>→</c>, then <c>⇒</c> and the verdict.</returns>
    public static string DescribeRequestFate(this IMessageHub hub, string messageId)
    {
        try
        {
            return hub is MessageHub concrete
                ? concrete.RequestFates.Describe(messageId)
                : "<no request-fate ledger: the hub is not a MessageHub>";
        }
        catch (Exception e)
        {
            return $"<request-fate trail unavailable: {e.GetType().Name}: {e.Message}>";
        }
    }

    /// <summary>
    /// Builds a new <see cref="IMessageHub"/> for <paramref name="address"/> from
    /// the given service provider, applying the optional configuration transform.
    /// The address's type is registered with the hub automatically.
    /// </summary>
    /// <param name="serviceProvider">Service provider used to resolve hub dependencies.</param>
    /// <param name="address">The address that identifies the new hub.</param>
    /// <param name="configuration">Optional configuration transform; identity if omitted.</param>
    /// <returns>The constructed hub.</returns>
    public static IMessageHub CreateMessageHub(this IServiceProvider serviceProvider, Address address, Func<MessageHubConfiguration, MessageHubConfiguration>? configuration = null)
    {
        // The configuration's constructor registers the address type already.
        var hubSetup = new MessageHubConfiguration(serviceProvider, address);
        configuration ??= x => x;
        return configuration(hubSetup).Build(serviceProvider, address);
    }

    /// <summary>
    /// Reads the originating request id stamped on a delivery's properties, if any.
    /// </summary>
    /// <param name="delivery">The delivery to inspect.</param>
    /// <returns>The request id, or null when the delivery is not a response to a tracked request.</returns>
    public static string? GetRequestId(this IMessageDelivery delivery)
        => delivery.Properties.GetValueOrDefault(PostOptions.RequestId) as string;

    /// <summary>
    /// Subscribes to the response for an already-posted <paramref name="delivery"/> as an observable.
    /// Emits exactly one IMessageDelivery on the response (or an error). Replaces the
    /// Task-returning RegisterCallback overloads — IObservable composes cleanly with Subscribe(onNext, onError),
    /// so DeliveryFailure flows through onError as a DeliveryFailureException without the
    /// Task-await temptation that deadlocks hub handlers.
    /// </summary>
    public static IObservable<IMessageDelivery> Observe(this IMessageHub hub, IMessageDelivery delivery)
        => hub.Observe(delivery);

    /// <summary>
    /// Posts <paramref name="request"/> under a CALLER-SUPPLIED message id and observes the
    /// response, registering the subject BEFORE the post — the #2882 seam.
    ///
    /// <para>🚨 <b>Why the id must come from the caller.</b> The self-minting overload applies
    /// <see cref="PostOptions.WithMessageId"/> AFTER the caller's options, so an id cannot be
    /// forced through it — and the cross-hub write needs the id up front to arm
    /// <c>LatePatchResponseRegistry</c> before the post. The previous <c>Post(...)</c> +
    /// <c>Observe(delivery)</c> shape registered the subject after the post, and the hub DROPS a
    /// response whose id has no registered subject yet — against a WARM owner answering in
    /// sub-millisecond time, a thread-pool preemption between the two calls lost the verdict and
    /// the caller waited out the full 31 s outer bound. The read path had the identical defect,
    /// fixed the identical way (see <c>GetMeshNode</c>'s Issue()).</para>
    /// </summary>
    /// <returns>The response observable, or <c>null</c> when the target address could not be
    /// resolved (the post returned null) — the registered subject is already cleaned up.</returns>
    public static IObservable<IMessageDelivery>? Observe(
        this IMessageHub hub, object request, Func<PostOptions, PostOptions> options, string messageId)
        => hub.Observe(request, options, messageId);

    /// <summary>
    /// Posts <paramref name="request"/> and observes the typed response.
    /// <para>
    /// Registers the response subject BEFORE posting (<c>MessageHub.Observe</c> allocates the
    /// message id, calls <c>GetOrAddResponseSubject(messageId, …)</c>, and only THEN posts with
    /// <see cref="PostOptions.WithMessageId"/>) so a synchronously-handled response can't slip
    /// through before the subject exists — an unmatched correlation id is DROPPED. Emits exactly one
    /// <see cref="IMessageDelivery{TResponse}"/> on the response, or <c>OnError</c> for
    /// <see cref="DeliveryFailureException"/> / <see cref="TimeoutException"/>.
    /// </para>
    /// </summary>
    public static IObservable<IMessageDelivery<TResponse>> Observe<TResponse>(
        this IMessageHub hub,
        IRequest<TResponse> request,
        Func<PostOptions, PostOptions>? options = null)
        => hub.Observe((object)request, options ?? (o => o))
            .Select(d => d is IMessageDelivery<TResponse> typed
                ? typed
                : throw new InvalidOperationException(
                    $"Observe<{typeof(TResponse).Name}>: unexpected response type {d.Message?.GetType().Name ?? "null"}"));

    /// <summary>
    /// Posts <paramref name="request"/> and observes a STREAMED response: the response parts the
    /// handler sends (<see cref="PostResponsePart"/>), in sequence order, then its terminal reply
    /// (<see cref="PostFinalResponse"/>), then completion. Cold: the request is posted on Subscribe.
    ///
    /// <para>Every part restarts the request's silence deadline
    /// (<see cref="MessageHubConfiguration.RequestTimeout"/>), so a long answer that keeps arriving is
    /// never cut and one that goes quiet is. A handler answers in parts only when the request carries
    /// <see cref="PostOptions.AcceptsResponseParts"/>, which this method stamps; a handler that does
    /// not stream answers once, and the stream is then that one reply.</para>
    ///
    /// <para>Manual: <c>Doc/Architecture/StreamedResponses</c>.</para>
    /// </summary>
    /// <param name="hub">The awaiting hub; it receives the parts and the reply.</param>
    /// <param name="request">The request.</param>
    /// <param name="options">Addressing for the post (at least the target).</param>
    /// <returns>The parts in order, then the terminal reply. A part is recognised by
    /// <see cref="IsResponsePart"/>.</returns>
    public static IObservable<IMessageDelivery> ObserveStreamed(
        this IMessageHub hub, object request, Func<PostOptions, PostOptions> options)
        => hub is MessageHub concrete
            ? concrete.ObserveStreamed(request, options)
            // A hub that is not the platform's own cannot register parts; it is answered once,
            // which is exactly what a handler sends a request that does not accept parts.
            : Observable.Defer(() => hub.Observe(request, options));

    /// <summary>
    /// True when <paramref name="request"/> was posted by a caller that awaits a STREAMED response
    /// (<see cref="ObserveStreamed"/>), so its handler may answer in parts. When false the handler
    /// must answer with ONE reply: a part would be read as the reply.
    /// </summary>
    /// <param name="request">The request delivery being handled.</param>
    public static bool AcceptsResponseParts(this IMessageDelivery request)
        => request.Properties.ContainsKey(PostOptions.AcceptsResponseParts);

    /// <summary>True when <paramref name="delivery"/> is a response PART rather than the terminal reply.</summary>
    /// <param name="delivery">A delivery emitted by <see cref="ObserveStreamed"/>.</param>
    public static bool IsResponsePart(this IMessageDelivery delivery)
        => delivery.Properties.ContainsKey(PostOptions.ResponsePart);

    /// <summary>
    /// Sends one PART of a streamed response to the hub awaiting <paramref name="request"/>.
    /// Number the parts 0, 1, 2, … in the order they are meant to be read; the awaiting hub re-orders
    /// them by that number, because a transport may not preserve posting order. Send parts only when
    /// <see cref="AcceptsResponseParts"/> is true, and end with <see cref="PostFinalResponse"/>.
    /// </summary>
    /// <param name="hub">The handling hub — it posts the part.</param>
    /// <param name="request">The request delivery being answered.</param>
    /// <param name="part">The part's message (a type registered on both ends).</param>
    /// <param name="sequence">The part's zero-based number.</param>
    /// <returns>The posted delivery, or null when it could not be routed.</returns>
    public static IMessageDelivery? PostResponsePart(this IMessageHub hub, IMessageDelivery request, object part, long sequence)
        => hub.Post(part, o => o.ResponseFor(request)
            .WithProperty(PostOptions.ResponsePart, sequence.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    /// <summary>
    /// Sends the TERMINAL reply of a streamed response, naming how many parts were sent before it, so
    /// the awaiting hub completes only once all of them have been delivered.
    /// </summary>
    /// <param name="hub">The handling hub — it posts the reply.</param>
    /// <param name="request">The request delivery being answered.</param>
    /// <param name="reply">The reply message.</param>
    /// <param name="partCount">How many parts were sent (0 when none).</param>
    /// <returns>The posted delivery, or null when it could not be routed.</returns>
    public static IMessageDelivery? PostFinalResponse(this IMessageHub hub, IMessageDelivery request, object reply, long partCount)
        => hub.Post(reply, o => o.ResponseFor(request)
            .WithProperty(PostOptions.ResponsePartCount, partCount.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    /// <summary>
    /// Records one stage on the handler-side trail of an awaited request (issue #981), from a
    /// HANDLER that owes its reply from work it detached off the rule chain.
    ///
    /// <para>Use it at the terminal arms of that work — emitted / completed-empty / faulted — so a
    /// pending-callback report can say which of the three happened instead of only "no reply yet".
    /// A chain that completes EMPTY posts nothing and leaves the caller waiting forever; without a
    /// stage recorded there it is indistinguishable from a chain that is merely slow.</para>
    ///
    /// <para>Cheap and safe to call unconditionally: it is a no-op unless some hub in this tree is
    /// currently awaiting <paramref name="requestId"/>, and it never throws.</para>
    /// </summary>
    /// <param name="hub">The hub handling the request.</param>
    /// <param name="requestId">The awaited request delivery's id — <c>request.Id</c>.</param>
    /// <param name="stage">The stage description, e.g. <c>CREATE_CHAIN_COMPLETED_EMPTY</c>.</param>
    public static void NoteRequestStage(this IMessageHub hub, string? requestId, string stage)
    {
        if (hub is MessageHub concrete)
            concrete.NoteRequestStage(requestId, stage);
    }

    /// <summary>
    /// Tells the hub awaiting <paramref name="request"/>'s reply that the work is still advancing
    /// (<see cref="RequestProgress"/>), which restarts that request's deadline: its
    /// <c>RequestTimeout</c> then measures silence, not total duration.
    ///
    /// <para>For a handler whose work is sized by the caller's data and reports its own progress —
    /// the recursive delete, whose server-side bound is already a no-progress watchdog. Report real
    /// progress only (a removal, an answered leg), never on a timer: a progress report sent while
    /// nothing advances would turn the caller's deadline into no deadline.</para>
    ///
    /// <para>Sent only when the request carries <see cref="PostOptions.AcceptsProgress"/>; a caller
    /// that does not understand the type would take it for the reply.</para>
    /// </summary>
    /// <param name="hub">The hub handling the request — it posts the report.</param>
    /// <param name="request">The awaited request delivery.</param>
    /// <param name="stage">What advanced — diagnostic only, recorded on the request's trail.</param>
    public static void ReportRequestProgress(this IMessageHub hub, IMessageDelivery request, string? stage = null)
    {
        if (!request.Properties.ContainsKey(PostOptions.AcceptsProgress) || request.Sender is null)
            return;
        hub.Post(new RequestProgress(stage), o => o.ResponseFor(request));
    }

    /// <summary>
    /// One tick once <paramref name="hub"/>'s <c>RequestTimeout</c> has elapsed, on the hub's own
    /// timeout clock (<see cref="MessageHubConfiguration.WithTimeoutClock"/>), then completion. Cold:
    /// the clock starts on Subscribe; disposing the subscription disarms it.
    ///
    /// <para>For a NOTICE that a reply awaited <see cref="PostOptions.WithoutSilenceBound"/> is
    /// overdue — "no answer yet" — never for a verdict: nothing is given up when it ticks, so it is
    /// not a timeout terminal (Doc/Architecture/TimeoutIsError).</para>
    /// </summary>
    /// <param name="hub">The hub whose budget and clock are used.</param>
    /// <returns>A one-shot signal.</returns>
    public static IObservable<System.Reactive.Unit> RequestBudgetElapsed(this IMessageHub hub)
    {
        var clock = hub.Configuration.TimeoutClock;
        var budget = hub.Configuration.RequestTimeout;
        return Observable.Create<System.Reactive.Unit>(observer =>
            clock.CreateTimer(_ =>
            {
                observer.OnNext(System.Reactive.Unit.Default);
                observer.OnCompleted();
            }, null, budget, System.Threading.Timeout.InfiniteTimeSpan));
    }

    /// <summary>
    /// Appends a routing-configuration lambda to the hub configuration. The lambda
    /// is applied to the hub's <see cref="RouteConfiguration"/> at build time,
    /// letting callers register address routes and handlers.
    /// </summary>
    /// <param name="config">The hub configuration to extend.</param>
    /// <param name="lambda">Transform that adds routes to the route configuration.</param>
    /// <returns>The updated hub configuration, for chaining.</returns>
    public static MessageHubConfiguration WithRoutes(this MessageHubConfiguration config,
        Func<RouteConfiguration, RouteConfiguration> lambda)
        => config.Set(config.GetListOfRouteLambdas().Add(lambda));

    internal static ImmutableList<Func<RouteConfiguration, RouteConfiguration>> GetListOfRouteLambdas(
        this MessageHubConfiguration config)
        => config.Get<ImmutableList<Func<RouteConfiguration, RouteConfiguration>>>() ?? [];


    /// <summary>
    /// Gets the <see cref="ITypeRegistry"/> associated with the hub (resolved from
    /// its service provider).
    /// </summary>
    /// <param name="hub">The hub whose type registry to retrieve.</param>
    /// <returns>The hub's type registry.</returns>
    public static ITypeRegistry GetTypeRegistry(this IMessageHub hub)
        => hub.ServiceProvider.GetTypeRegistry();
    /// <summary>
    /// Resolves the <see cref="ITypeRegistry"/> from a service provider.
    /// </summary>
    /// <param name="serviceProvider">The service provider to resolve from.</param>
    /// <returns>The registered type registry.</returns>
    public static ITypeRegistry GetTypeRegistry(this IServiceProvider serviceProvider)
        => serviceProvider.GetRequiredService<ITypeRegistry>();

    /// <summary>
    /// Creates a new type registry that can be used at the mesh level.
    /// Hub-level type registries will inherit from this registry if registered as ITypeRegistry.
    /// </summary>
    /// <param name="parent">Optional parent registry to inherit from</param>
    /// <returns>A new type registry</returns>
    public static ITypeRegistry CreateTypeRegistry(ITypeRegistry? parent = null)
        => new TypeRegistry(parent);

    /// <summary>
    /// Splits an address-shaped instance into its type and id parts. Accepts a
    /// <c>JsonObject</c> (reads the serialized type property) or an
    /// address string in <c>AddressType/AddressId</c> form.
    /// </summary>
    /// <param name="instance">The address instance or JSON object to parse.</param>
    /// <returns>A tuple of the address type and the (possibly multi-segment) address id.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a string address is not in <c>AddressType/AddressId</c> form.</exception>
    public static (string AddressType, string AddressId) GetAddressTypeAndId(object instance)
    {
        if (instance is JsonObject jObj)
            return (jObj[EntitySerializationExtensions.TypeProperty]?.ToString() ?? string.Empty, jObj[EntitySerializationExtensions.TypeProperty]?.ToString() ?? string.Empty);

        var s = instance.ToString();
        var split = s!.Split('/');
        if (split.Length < 2)
            throw new InvalidOperationException($"Address {s} is not in the correct format. Expected format is AddressType/AddressId");

        return (split[0], string.Join('/', split.Skip(1)));
    }

    /// <summary>
    /// Returns the address as type <typeparamref name="T"/> if it is (or its
    /// host-stripped form is) of that type; otherwise the default.
    /// </summary>
    /// <typeparam name="T">The target address type.</typeparam>
    /// <param name="address">The address to match.</param>
    /// <returns>The matching address of type <typeparamref name="T"/>, or default if none matches.</returns>
    public static T? GetAddressOfType<T>(object address)
    {
        if (address is T ret)
            return ret;
        if (address is Address { Host: not null } hosted)
            return GetAddressOfType<T>(hosted with { Host = null });
        return default;
    }

    /// <summary>
    /// Returns the address whose <c>Type</c> matches <paramref name="addressType"/>,
    /// checking the address and its host-stripped form; otherwise null.
    /// </summary>
    /// <param name="address">The address to match.</param>
    /// <param name="addressType">The address type string to match against.</param>
    /// <returns>The matching <see cref="Address"/>, or null if none matches.</returns>
    public static Address? GetAddressOfType(object address, string addressType)
    {
        if (address is Address addr && addr.Type == addressType)
            return addr;
        if (address is Address { Host: not null } hosted)
            return GetAddressOfType(hosted with { Host = null }, addressType);
        return null;
    }

    /// <summary>
    /// Parses an address string into an <see cref="Address"/>, honouring the
    /// <c>@</c> separator for hosted addresses (via the implicit string-to-address
    /// conversion).
    /// </summary>
    /// <param name="hub">The hub the call is made against (not otherwise used).</param>
    /// <param name="address">The address string to parse.</param>
    /// <returns>The parsed address.</returns>
    public static Address GetAddress(this IMessageHub hub, string address)
    {
        // Use implicit conversion which handles @ separator for hosted addresses
        return address;
    }


    /// <summary>
    /// Starts a step of work this hub's activation owns, and holds it until the returned scope is
    /// disposed. Dispose the scope in the step's finally (<c>Observable.Using</c> or <c>using</c>),
    /// so a faulted step releases it too.
    /// <para>On EVERY host it marks the <see cref="HubStepsInFlight"/> of the hub AND of every
    /// ancestor up its parent chain, so a recycle that must not drop the step (a module swap's recycle
    /// wave) waits for it to end (#7324). A step held on a hosted CHILD (a thread's execution hub, a
    /// layout area) therefore keeps its owning per-node activation from being recycled under it: the
    /// wave reads the owner's marker, and tearing the owner down tears the child down too. On Orleans it
    /// also keeps the grain alive (GrainLongRunningOperationCallback: RegisterGrainTimer plus
    /// DelayDeactivation). In-process there is no grain to keep alive, and the marker is the
    /// whole hold.</para>
    /// </summary>
    /// <param name="hub">The hub whose step this is.</param>
    /// <returns>The step's hold. Disposing it more than once releases it once.</returns>
    public static IDisposable BeginAsyncOperation(this IMessageHub hub)
    {
        var step = MarkStepOnChain(hub);
        // Walk parent chain to find the grain-level callback
        var current = hub;
        while (current != null)
        {
            var callback = current.Configuration.Get<GrainLongRunningOperationCallback>();
            if (callback != null)
                return new CompositeDisposable(callback.BeginOperation(), step);
            var parent = current.Configuration.ParentHub;
            if (parent == current) break;
            current = parent;
        }

        // No grain callback anywhere in the parent chain ⇒ we're in monolith
        // mode (or in a hub kind that has no long-running-operation support).
        // There is no grain hold to take here, never a heartbeat. The
        // previous shape posted HeartBeatEvent on a 25s Observable.Interval
        // intending to "stop on first DeliveryFailure when no handler is
        // registered" — but the heartbeat timer runs on a background thread
        // with no user identity, so the post pipeline records null
        // AccessContext on HeartBeatEvent. The receiving hub's "no handler"
        // path posts DeliveryFailure with PostOptions.ResponseFor(delivery),
        // which inherits that null AccessContext. The pipeline then fails
        // closed dropping the DeliveryFailure → the sender's OnError never
        // fires → the timer loops forever. Symptom: testhost stays alive
        // 5+ minutes after every test in the project finished, emitting
        // "No handler found for HeartBeatEvent" + "DeliveryFailure posted
        // with no AccessContext" every 25 s until the runner kills the host.
        // In monolith there's nothing for the heartbeat to keep alive anyway
        // (no grain to delay-deactivate), so no grain hold is the correct shape. The step's
        // in-flight mark is all that is left (#7324).
        return step;
    }

    /// <summary>
    /// <see cref="BeginAsyncOperation"/> for an operation that is BOUNDED BY DESIGN and may outlive the
    /// grain's default keep-alive cap of 30 minutes (#147): a control-plane wait on a rollout budget,
    /// a supervised verify. On Orleans the hold keeps the activation alive for up to
    /// <paramref name="maxDuration"/> (clamped by the grain to its ceiling) instead of the default cap,
    /// which is meant for a HUNG operation with no bound of its own — applied to a bounded wait it tore
    /// the activation down every ~31 minutes and a replacement re-adopted the wait (#9159). Past the
    /// bound the grain deactivates exactly as before. On a grain that predates the bounded callback the
    /// hold falls back to <see cref="BeginAsyncOperation"/>'s, and in-process it is the step marker
    /// alone. A separately NAMED method rather than an overload, so no existing <c>cref</c> to
    /// <see cref="BeginAsyncOperation"/> becomes ambiguous.
    /// </summary>
    /// <param name="hub">The hub whose step this is.</param>
    /// <param name="maxDuration">The longest this operation can legitimately run.</param>
    /// <returns>The step's hold. Disposing it more than once releases it once.</returns>
    public static IDisposable BeginBoundedAsyncOperation(this IMessageHub hub, TimeSpan maxDuration)
    {
        var current = hub;
        while (current != null)
        {
            if (current.Configuration.Get<GrainBoundedOperationCallback>() is { } bounded)
                return new CompositeDisposable(bounded.BeginOperation(maxDuration), MarkStepOnChain(hub));
            var parent = current.Configuration.ParentHub;
            if (parent == current) break;
            current = parent;
        }
        return hub.BeginAsyncOperation();
    }

    /// <summary>Marks one step in flight on <paramref name="hub"/> and on every ancestor up its parent
    /// chain; the returned scope releases every mark exactly once.</summary>
    private static IDisposable MarkStepOnChain(IMessageHub hub)
    {
        var marks = new CompositeDisposable();
        var current = hub;
        while (current != null)
        {
            if (current.Get<HubStepsInFlight>() is { } steps)
                marks.Add(steps.Begin());
            var parent = current.Configuration.ParentHub;
            if (parent == current) break;
            current = parent;
        }
        return marks;
    }

    /// <summary>
    /// Requests immediate deactivation of the Orleans grain hosting this hub, WITHOUT
    /// going through the hub's message queue. Walks the parent hub chain (like
    /// <see cref="BeginAsyncOperation"/>) because <see cref="GrainDeactivateCallback"/>
    /// is set on the grain's top-level hub, not on child hubs (threads' <c>_Exec</c>,
    /// messages, …).
    /// <para>This is the #147 escape hatch: the grain-hosted hub's action block runs on
    /// the grain's ActivationTaskScheduler, so when a stuck round wedges that scheduler
    /// every message-shaped rescue (including a watchdog's <c>stream.Update</c>) joins
    /// the blocked backlog and is never processed. The callback deactivates the grain
    /// out-of-band; deactivation disposes the hub, which cancels the round's
    /// CancellationTokenSource via <c>RegisterForDisposal</c> and tears down the stuck
    /// call. The next access re-activates the grain fresh.</para>
    /// </summary>
    /// <param name="hub">The hub (or a child of the hub) whose hosting grain should deactivate.</param>
    /// <returns>
    /// <c>true</c> when a grain callback was found and invoked; <c>false</c> in monolith
    /// hosting (no grain — nothing to deactivate; callers treat this as a no-op).
    /// </returns>
    public static bool RequestGrainDeactivation(this IMessageHub hub)
    {
        var current = hub;
        while (current != null)
        {
            // Refuse-and-complete once disposal has begun: deactivation is a rescue for a
            // LIVE wedged hub, and a disposing hub is already being torn down — the rescue's
            // goal. Walking further would read Configuration.ParentHub, which RESOLVES from
            // the hub's ServiceProvider: on a disposed container that throws
            // ObjectDisposedException — and the callers of this method are error sinks
            // (watchdog OnError on a bare Rx timer thread), where the throw escapes as a
            // process-fatal unhandled exception (the Threading.Test/AI.Test CI catastrophic
            // failures).
            if (current.IsDisposing)
                return false;
            var callback = current.Configuration.Get<GrainDeactivateCallback>();
            if (callback != null)
            {
                callback.Invoke();
                return true;
            }
            var parent = current.Configuration.ParentHub;
            if (parent == current) break;
            current = parent;
        }
        return false;
    }
}
