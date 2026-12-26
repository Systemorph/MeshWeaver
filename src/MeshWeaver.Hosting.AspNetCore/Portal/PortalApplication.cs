using MeshWeaver.ContentCollections;
using MeshWeaver.Kernel;
using MeshWeaver.Layout;
using MeshWeaver.Layout.Client;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace MeshWeaver.Hosting.AspNetCore.Portal;

/// <summary>
/// Manages the portal hub for a Blazor session — <b>one portal hub per interactive
/// circuit (per browser tab)</b>, shared across every <see cref="PortalApplication"/>
/// instance the DI container creates within that circuit. The portal hub is a local
/// sub-hub — no MeshNode in the catalog needed.
///
/// <para>🚨 Why "per circuit" and NOT "per construction": <see cref="PortalApplication"/>
/// is registered as <c>Scoped</c>. In Blazor Web hybrid (SSR + Interactive Server) mode
/// every HTTP request gets its own scope (UserContextMiddleware, OnboardingMiddleware,
/// ContentPage SSR/prerender pass) AND the interactive WebSocket circuit gets its own,
/// long-lived scope. With a <c>Guid.NewGuid()</c>-per-construction portal address every
/// scope created a brand-new portal hub: 4–6 transient portals per page navigation plus
/// one per circuit. Each portal opened its own remote streams, each stream wired a 45-s
/// <see cref="HeartBeatEvent"/> timer, and responses to messages submitted from a portal
/// (e.g. chat) routed back to whichever scope-specific portal submitted — by the time the
/// response arrived that scope was disposed. Symptom: chat "Allocating agent…" spinner
/// that never advances; a heartbeat storm.</para>
///
/// <para>The fix: key the portal address on the <b>stable per-circuit id</b> from
/// <see cref="ICircuitContextAccessor.CircuitId"/> (captured once from <c>Circuit.Id</c>
/// by the circuit handler on open). All <see cref="PortalApplication"/> instances within
/// one circuit see the same circuit-scoped accessor instance, hence the same id, hence the
/// same hub via <c>hub.GetHostedHub(address, …)</c> (idempotent — returns the existing hub
/// if already registered). Disposal of one wrapper does NOT dispose the shared hub — the
/// parent mesh hub owns its lifetime.</para>
///
/// <para>SSR / prerender / middleware scopes have no circuit, so
/// <see cref="ICircuitContextAccessor.CircuitId"/> is <see langword="null"/>; those fall
/// back to the user's identity ON THIS REPLICA, <c>portal/{userId}-{meshId}</c> (or
/// <c>portal/anonymous-{meshId}</c> before the user is resolved), so the short-lived render passes
/// still share one portal per process instead of minting a per-request hub. These SSR portals never
/// submit chat.</para>
///
/// <para>🚨 <b>The mesh id is what makes the answer come back</b> (#10200). An address names ONE hub
/// in the cluster. Without the id every replica hosted a hub called <c>portal/{userId}</c>, and the
/// answer to a request went to the replica that hosted the TARGET, whose own hub of that name had
/// asked nothing — the asker timed out after 60 s although the handler had run. The same convention
/// as <c>portal/nodeops-{meshId}</c> and <c>portal/reads-{meshId}</c>.</para>
/// </summary>
public class PortalApplication : IDisposable
{
    /// <summary>The per-circuit portal hub created or reused for this Blazor circuit.</summary>
    public IMessageHub Hub { get; }

    /// <summary>
    /// Creates or reuses a portal hub keyed to the current Blazor circuit or user identity.
    /// </summary>
    /// <param name="hub">The parent mesh hub; the portal hub is registered as a hosted child hub.</param>
    /// <param name="routingService">Wired into the portal hub to register the navigation stream.</param>
    /// <param name="navigationService">Handles inbound <c>NavigationRequest</c> messages from the portal hub.</param>
    /// <param name="circuitContextAccessor">Supplies the stable circuit id and the circuit user for access-context stamping.</param>
    /// <param name="errorSink">Receives un-awaited post failures from the portal hub and surfaces them as GUI modals.</param>
    public PortalApplication(
        IMessageHub hub,
        IRoutingService routingService,
        INavigationService navigationService,
        ICircuitContextAccessor circuitContextAccessor,
        PortalErrorSink errorSink)
    {
        // Prefer a stable per-circuit id (one portal hub per browser tab). The accessor is
        // resolved from the SAME DI scope that constructs this PortalApplication (the Blazor
        // circuit scope for interactive components; the HTTP request scope for SSR/middleware)
        // — NOT from hub.ServiceProvider, which is the mesh hub's own container and would not
        // carry the circuit-scoped instance. Within one circuit the accessor is a single
        // instance written once on circuit open, so every PortalApplication in that circuit
        // reads the identical id. When there is no circuit (SSR / prerender / middleware
        // scopes) CircuitId is null and we fall back to the user's stable identity, finally
        // to "anonymous" before the user is resolved — always qualified by THIS process's mesh id,
        // because every replica has such scopes and an address may name only one hub (#10200).
        var circuitId = circuitContextAccessor.CircuitId;
        string portalId;
        if (!string.IsNullOrEmpty(circuitId))
        {
            portalId = circuitId;
        }
        else
        {
            var accessService = hub.ServiceProvider.GetService<AccessService>();
            var viewer = accessService?.Context?.ObjectId
                         ?? accessService?.CircuitContext?.ObjectId
                         ?? "anonymous";
            portalId = $"{viewer}-{hub.GetMeshHub().Address.Id}";
        }

        // The per-circuit user. The portal hub posts layout/agent/model SubscribeRequests on
        // its OWN action-block thread, where the mesh-wide AccessService AsyncLocals are wiped
        // and its persistent fallback is cleared per inbound activity — so without an explicit
        // per-hub identity those posts carry a NULL AccessContext and RLS denies (the empty
        // agent registry). Stamp the circuit user via a per-hub PostPipeline step so every post
        // from this hub is attributed to the user regardless of thread. Read from the
        // per-circuit accessor (written by CircuitAccessHandler) — NOT the mesh-wide
        // persistentCircuitContext, which is shared across circuits and cleared per activity.
        //
        // 🚨 Read the accessor PER POST, never snapshot it here. The hub's config factory runs once,
        // on first creation, so a snapshot pins whatever identity happened to be resolved at that
        // instant for the whole circuit. Two writers legitimately refine it afterwards —
        // onboarding, and the degraded-identity repair when the mesh user index could not answer on
        // open — and with a snapshot neither reached the portal hub: it kept stamping the seeded
        // identity, so every layout/agent/model subscribe it made afterwards carried the DEFAULT
        // locale and rendered English for a viewer whose profile says otherwise.
        Func<AccessContext?> circuitUser = () => circuitContextAccessor.UserContext;

        // Static contributions first, then the runtime ones. Statically-referenced view packs are
        // the platform baseline; a plugin registering the same mapping is the more specific choice
        // and must therefore win, which with last-writer-wins semantics means it applies later.
        var layoutConfiguration = hub.ServiceProvider.GetRequiredService<ILayoutClient>().Configuration;
        var contributed = hub.ServiceProvider.GetService<PortalConfigurationRegistry>()?.Current ?? [];

        Hub = hub.GetHostedHub(AddressExtensions.CreatePortalAddress(portalId),
            c =>
                layoutConfiguration
                    .PortalConfiguration
                    .AddRange(contributed.Select(contribution => contribution.Configure))
                    .Aggregate(DefaultPortalConfig(c, routingService, navigationService, circuitUser, errorSink),
                        (cc, ccc) => ccc.Invoke(cc)))!;
    }

    /// <summary>
    /// Applies the standard portal configuration to a hub configuration: error reporting, circuit-user
    /// access-context stamping, routing, content collections,
    /// and a navigation handler.
    /// </summary>
    /// <param name="config">The base hub configuration to extend.</param>
    /// <param name="routingService">Registered to provide the navigation stream on hub initialization.</param>
    /// <param name="navigationService">Handles <c>NavigationRequest</c> messages by calling <c>NavigateTo</c>.</param>
    /// <param name="circuitUser">When non-null, a post-pipeline step stamps the user it returns on
    /// every outbound message that lacks an access context. A PROVIDER, not a value: the circuit's
    /// identity can be refined after this hub is configured (onboarding, and the repair for a
    /// circuit that opened before the mesh user index could answer), and those refinements must
    /// reach the posts this hub makes afterwards. Returning null stamps nothing.</param>
    /// <param name="errorSink">When non-null, un-awaited delivery failures are pushed to this sink instead of being silently logged.</param>
    /// <returns>The modified hub configuration.</returns>
    public static MessageHubConfiguration DefaultPortalConfig(MessageHubConfiguration config,
        IRoutingService routingService, INavigationService navigationService,
        Func<AccessContext?>? circuitUser = null, PortalErrorSink? errorSink = null)
    {
        // Surface un-awaited failed posts originating from this portal hub to the GUI as a
        // modal (PortalErrorModal subscribes to the sink). Awaited failures already surface
        // per-callsite via the response callback's OnError; this catches the silent ones
        // (stream.Update writes, fire-and-forget posts). See PortalErrorSink.
        if (errorSink is not null)
            config = config.WithPortalErrorReporting(errorSink);
        // 🚨 Node CRUD issued from this circuit's hub runs on the PORTAL hub, never the mesh router —
        // MeshExtensions.NodeOperationTarget walks up to the nearest hub that declared itself an
        // execution target. The portal hub qualifies because it carries no per-node access pipeline;
        // a per-node hub deliberately does not (see WithNodeOperationExecution).
        config = config.WithNodeOperationExecution();
        // 🚨 SOURCE of the never-null AccessContext invariant for the portal hub.
        // This PostPipeline step runs OUTERMOST (added after UserServicePostPipeline, and
        // AddPipeline wraps outer-first) so it stamps the circuit user BEFORE
        // UserServicePostPipeline's stamp/throw logic runs. When a post already carries an
        // AccessContext (ImpersonateAsHub/AsSystem at the callsite, or a response inheriting
        // the request's identity via ResponseFor) we leave it untouched. When it does not, we
        // stamp the circuit user — so the portal hub's layout/agent/model subscribes are
        // attributed to the logged-in user and RLS returns their data instead of denying.
        //
        // 🚨 The user is a PROVIDER, resolved per post, not a value captured when the hub was
        // configured. The circuit's identity is legitimately refined AFTER the hub exists (an
        // onboarding that resolves the username; the repair that runs when the mesh user index
        // could not answer on circuit open), and a captured value made those refinements invisible
        // to every post this hub made for the rest of the circuit — wrong Name, wrong time zone and
        // wrong UI language on a viewer whose profile says otherwise. A null from the provider is
        // the same "no circuit user" case a null value used to be, and stamps nothing.
        if (circuitUser is not null)
            config = config.AddPostPipeline(syncPipeline =>
                syncPipeline.AddPipeline((d, next) =>
                {
                    if (d.AccessContext is not null)
                        return next(d);
                    var user = circuitUser();
                    return next(user is null ? d : d.SetAccessContext(user));
                }));
        // Every polymorphic UiControl subtype the portal may receive from a remote layout stream
        // has to be visible to this hub's TypeRegistry (its own, or a parent's up the chain) so
        // PolymorphicTypeInfoResolver can build the JsonDerivedType mapping for UiControl
        // deserialization. A module whose controls or messages reach the portal registers them
        // itself, through the layout client's PortalConfiguration or WithPortalConfiguration —
        // the document-export types are registered that way by MeshWeaver.Blazor, which owns
        // their contract.
        return config.WithInitialization(hub =>
                hub.RegisterForDisposal(routingService.RegisterStream(hub)))
            // Route kernel addresses to local hosted hubs — never delegate to grains.
            .WithRoutes(routes => routes.RouteAddressToHostedHub(
                AddressExtensions.KernelType,
                c => c.AddKernelSubHubHandlers()))
            .AddContentCollections()
            .WithHandler<NavigationRequest>((_, delivery) =>
            {
                var msg = delivery.Message;
                navigationService.NavigateTo(new NavigationOptions(msg.Uri)
                {
                    ForceLoad = msg.ForceLoad,
                    Replace = msg.Replace,
                    Target = msg.Target
                });
                return delivery.Processed();
            });
    }

    /// <summary>
    /// No-op: the portal hub's lifetime is managed by the parent mesh hub, not by this wrapper.
    /// Disposing individual wrappers within the same circuit must not tear down the shared hub.
    /// </summary>
    public void Dispose()
    {
        // Do NOT dispose Hub here. The hub is shared across every PortalApplication
        // wrapper instance that resolves to the same address (one per circuit, plus the
        // transient SSR/middleware wrappers that fall back to the user-identity address).
        // Its lifetime is owned by the parent mesh hub (GetHostedHub). Disposing it from a
        // transient SSR scope would tear down the live circuit's portal mid-session.
    }
}
