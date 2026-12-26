---
Name: Access Context Propagation
Description: "How a user's AccessContext (identity baton) flows through async hops, message hand-offs, handlers, and hub grain activations — and how the framework keeps every write attributed to the right principal."
---

# AccessContext Propagation — the identity baton

A user's identity (`AccessContext`) flows from the authentication boundary through every async hop, every message hand-off, every handler, and every downstream post. The framework makes this look like a **single-threaded execution under one principal** — even when work crosses thread pools, schedulers, hubs, and grain activations.

This document explains the model, the six propagation phases, the sanctioned exceptions, and the anti-patterns to avoid.

> 🚨 **For the OWNER case — read [Owner Injection](/Doc/Architecture/OwnerInjection).** When a
> node's own hub acts with no live caller (a watcher tick, a deferred sync write, a cold-start
> activation), the node **owner** is the standing identity, injected everywhere and **carried
> forward via `CircuitContext`** (not `Context`, which is wiped across Rx hops). Genuine infra
> (doc sync, cache hydration) runs as System; an empty context is rejected, never faked. That page
> covers the cold-start submit deadlock this prevents.

> 🚨 **For CONTROL-PLANE operations — read [Authorize as Caller, Execute as System](/Doc/Architecture/AuthorizeAsCallerExecuteAsSystem).**
> An instance action, a governance pass, a sync or an operator step checks the caller's access
> EXPLICITLY (when the request is written and again before it runs), then executes as System. That
> is not an exception to this page: application writes on a user's behalf still carry the user's
> identity, and impersonation is never a substitute for the check.

---

## 🚨🚨🚨 THE INVARIANT: AccessContext must ALWAYS be set — never null

**Every message a hub posts carries an `AccessContext`. There is no null, and there is no fourth source — exactly three:**

| Source | Who | How |
|---|---|---|
| **User** | User-facing hubs — the per-circuit portal hub, HTTP-request hubs, per-node hubs handling a user's request | The user's `AccessContext` is live on the AsyncLocal (`AccessService.Context` / `CircuitContext`) when the hub posts. This is the **default** posting identity. |
| **System** | Framework infrastructure — **routing** (the courier) and **persistence** (the store) | The hub is declared `WithPostingIdentity(PostingIdentity.System)`; its own otherwise-unattributed posts are stamped `system-security` automatically (bypasses RLS — the courier/store is not user-gated). |
| **Owner** | Threads & activities | `AccessContextScope.FromNode(node)` → `node.CreatedBy` — the post runs under the thread/activity owner's credential. 🚨 In a REACTIVE pipeline resolve the identity and use `access.RunAs(owner, () => work)`, never `Observable.Using(() => AccessContextScope.FromNode(…), …)`: `FromNode`/`AsSystem` are `SwitchAccessContext`/`ImpersonateAsSystem` under another name, and `Using` latches the identity on the subscribing thread (#1790). |

### Posting identity is a per-hub CONFIGURATION decision, declared at hub startup

It must be **unambiguous which identity a hub posts under** — this is a config property, not a per-callsite concern. Set it once when the hub is built:

```csharp
// DEFAULT — user-facing hub. Posts as the ambient user; UNHAPPY when no user context.
config                                              // PostingIdentity.User (implicit)

// Framework infrastructure (routing, persistence). Posts as system-security.
config.WithPostingIdentity(PostingIdentity.System)
```

The three modes (`PostingIdentity` enum, consumed by `UserServicePostPipeline`):

1. **`User` (default).** The hub posts as the user — it **wants the identity set on the AsyncLocal `AccessService.Context`**. When that AsyncLocal is **not set** and the message is not exempt, the post is **UNHAPPY**: the PostPipeline **logs an error** (the CI tripwire on the `MeshWeaver.AccessContext` channel) and **fails the delivery immediately** — *no identity, no delivery*. The awaiting `hub.Observe(...)` gets a clean `OnError`; the post is **never** thrown out of `Post` (Post is fire-and-forget from countless callsites — a synchronous throw would be unobserved or crash an unrelated path) and **never** silently left null (that masked the empty-agent-registry / prod EventCalendar bug).
2. **`System`.** Routing and persistence. The hub's own otherwise-unattributed posts are stamped `system-security`. **Never overwrites** a user identity already on the delivery (a forwarded user delivery, or a response inheriting the request's identity via `ResponseFor`) — System is only the fallback for the hub's OWN posts.
3. **Cannot post → fail the delivery.** The `User`-mode fallback above *is* this: a hub that can resolve no identity does not get to post a non-exempt application message.

### Reading a refusal: the Error names the HUB, the companion line names the CALLER

The refusal's Error line (`MeshWeaver.AccessContext`, *"AccessContext must never be null for an application post … hub=…, message=…, target=…"*) names the **sending hub**. For a per-node or per-circuit hub that identifies the caller. For the mesh's shared seams it does not: `portal/reads-{meshId}` and `portal/nodeops-{meshId}` post on behalf of **every root-hub holder in the process** — a Blazor component holding the injected hub, a mesh singleton, an Rx callback off a change feed. Production logged 47 such refusals from `portal/reads-…` in six hours and the sender could not be named from the line (#5227).

The guard runs synchronously inside `Post`, so every refusal also writes a **companion Warning** on its own category, `MeshWeaver.AccessContext.PostSite`:

```text
PostPipeline: unattributed post site — hub=portal/reads-…, message=GetDataRequest, target=Store; posted from:
   at MeshWeaver.Messaging.MessageHub.Post
   at …the caller's own frames…
   (N Rx/threading/async or overflow frame(s) elided)
```

It carries the post's own call chain, as `Type.Method` frames with no file info, up to 40 frames. Rx, threading and async-machinery frames are elided and counted. An async method shows up as its state-machine type, and that type's name contains the method name. To find the sender, read the companion line that has the same `hub`, `message` and `target` in the same second on the same pod. A `Logs` InstanceAction on `"unattributed post site"` returns these lines.

The companion line is on a **separate** category because the Error line's text is two things at once. It is the CI tripwire, and it is what the incident tracker fingerprints on. If the stack were in that text, every caller would mint its own incident. `UnattributedPostNamesItsSiteTest` pins three things: the refusal still happens, the Error text contains no frames, and the companion line names the method that subscribed.

### Exempt traffic — the only messages that may carry a null context

Genuinely identity-free framework traffic is exempt from the never-null rule and is delivered (not failed) even with no context:

- **`[SystemMessage]`** — heartbeats, hub-lifecycle, subscription management, `SetCurrentRequest`, `SaveMeshNodeRequest`. (`DeleteMeshNodeRequest` is no longer one: it is forwarded to the validated delete under the delivery's own identity, and a delivery without one is refused.)
- **`[CanBeIgnored]`** — fire-and-forget control (Shutdown / Dispose / HeartBeat) with no awaiting requester.
- **`DeliveryFailure`** — the courier's own error channel (inherits the request's identity via `ResponseFor` when there is one; failing it would turn a NACK into a NACK-of-a-NACK).

### 🚨 Cross-cutting: only hubs REGISTERED IN THE MESH may post

This invariant only holds if **every posting hub is a real, registered participant in the mesh** — exactly how the portal hub is keyed and registered (`PortalApplication` → `hub.GetHostedHub(CreatePortalAddress(circuitId), …)`, one hub per circuit, addressable + routable). **A hub that is not registered in the mesh is not allowed to post** — *except a hosted hub*, which is registered with (and owned by) its parent via `GetHostedHub`. The rule:

- **Posting hub ⇒ registered hub.** If something needs to originate messages, give it a proper mesh address and register it (a top-level hub in the mesh catalog, or a hosted sub-hub under a registered parent). Don't post from an ad-hoc, unaddressable object.
- **Declare its posting identity at registration.** A registered user-facing hub defaults to `User` and must carry the user's context; a registered infrastructure hub is `WithPostingIdentity(System)`.
- **The portal is the worked example.** It is per-circuit, keyed on the stable circuit id, carries the circuit user (via `ICircuitContextAccessor.UserContext` → a per-hub PostPipeline step that stamps the circuit user when a post has no ambient context), and is reachable through the mesh's stream-routed `portal/*` address type. Mirror that shape for any new posting hub.

This is a **cross-cutting concern**: it touches hub construction (`MessageHubConfiguration.WithPostingIdentity`), the post pipeline (`UserServicePostPipeline`), the circuit/auth boundary (`CircuitAccessHandler` → `CircuitContextAccessor`), routing and persistence (declared `System`), and every hub-registration site. Reference: memory `feedback_access_context_always_set`; tests `AccessContextNeverNullTest`, `PostPipelineAccessContextTest`, `SubscribeRequestIdentityRoutingTest`.

---

## Mental model — piecewise single-threaded flow

Think of the system as a chain of short, synchronous pieces of work. At any moment, exactly one piece is running on one thread under one principal. That principal is the **identity baton**.

The baton follows a predictable life cycle:

- **Starts** at the authentication boundary (Blazor circuit, Minimal API, or `ApiTokenAuthenticationHandler`).
- Is **set on `AsyncLocal`** at the start of every piece via `AccessService.Context`.
- Is **read from `AsyncLocal`** every time the piece posts a message, stamped onto `delivery.AccessContext`.
- **Travels with the delivery** across the async boundary — thread pool, Rx scheduler, grain hop, network.
- Is **read from `delivery.AccessContext`** by the next piece's dispatch code and restored onto `AsyncLocal` before the handler body runs.
- Is **restored** to its previous value when the piece finishes (wrapped in `try/finally`).

Inside any single piece, application code can ignore identity entirely — it's already correct. The framework owns every hand-off.

```mermaid
sequenceDiagram
    autonumber
    participant U as User
    participant MW as Auth Middleware<br/>(Blazor / API)
    participant H1 as Hub A action-block<br/>(thread-1)
    participant Q as Message queue<br/>(across boundary)
    participant H2 as Hub B action-block<br/>(thread-2)
    participant W as Watcher / Rx<br/>(thread-3)

    U->>MW: HTTP request (auth claims)
    activate MW
    MW->>MW: AccessService.SetContext(user)<br/>(AsyncLocal)
    Note over MW: piece-1 begins<br/>baton: user
    MW->>H1: hub.Post(MessageX)
    Note over MW,H1: PostPipeline reads AsyncLocal<br/>→ delivery.AccessContext = user
    deactivate MW

    activate Q
    Note over Q: delivery in flight<br/>baton on delivery
    Q->>H2: deliver(MessageX)
    deactivate Q

    activate H2
    H2->>H2: SetContext(delivery.AccessContext)<br/>before handler body
    Note over H2: piece-2 begins<br/>baton: user
    H2->>H2: handler runs<br/>(under user identity)
    H2->>H1: hub.Post(MessageY)
    Note over H2,H1: PostPipeline reads AsyncLocal<br/>→ delivery.AccessContext = user
    H2->>W: stream.Update(fn).Subscribe(callback)
    Note over H2,W: Update primitive captures<br/>user identity into closure<br/>(CarryAccessContext)
    H2->>H2: try/finally:<br/>SetContext(prev)
    Note over H2: piece-2 ends
    deactivate H2

    activate W
    Note over W: later, on Rx scheduler<br/>(AsyncLocal would be wiped)
    W->>W: SetContext(captured user)<br/>before callback
    Note over W: piece-3 begins<br/>baton: user (preserved)
    W->>H1: hub.Post(MessageZ)
    Note over W,H1: PostPipeline reads AsyncLocal<br/>→ delivery.AccessContext = user
    W->>W: SetContext(prev)
    Note over W: piece-3 ends
    deactivate W
```

> **The baton is never absent during a piece's execution.** Application code can trust `AccessService.Context` to reflect the originating user — that's the whole point.

<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 760 210" style="width:100%;max-width:760px;height:auto;display:block;margin:20px auto;">
  <defs>
    <marker id="arr" markerWidth="8" markerHeight="8" refX="7" refY="3.5" orient="auto">
      <path d="M0,0 L0,7 L8,3.5 z" fill="#90a4ae"/>
    </marker>
  </defs>
  <rect width="760" height="210" rx="12" fill="#1a1f2e"/>
  <text x="380" y="22" font-family="sans-serif" font-size="12" font-weight="bold" fill="#cfd8dc" text-anchor="middle" letter-spacing="1">IDENTITY BATON — 6-PHASE PROPAGATION</text>
  <rect x="18" y="36" width="100" height="54" rx="8" fill="#1565c0"/>
  <text x="68" y="58" font-family="sans-serif" font-size="11" font-weight="bold" fill="#fff" text-anchor="middle">Phase 1</text>
  <text x="68" y="73" font-family="sans-serif" font-size="9.5" fill="#bbdefb" text-anchor="middle">Auth Middleware</text>
  <text x="68" y="85" font-family="sans-serif" font-size="9" fill="#90caf9" text-anchor="middle">sets AsyncLocal</text>
  <rect x="148" y="36" width="100" height="54" rx="8" fill="#283593"/>
  <text x="198" y="58" font-family="sans-serif" font-size="11" font-weight="bold" fill="#fff" text-anchor="middle">Phase 2</text>
  <text x="198" y="73" font-family="sans-serif" font-size="9.5" fill="#c5cae9" text-anchor="middle">PostPipeline</text>
  <text x="198" y="85" font-family="sans-serif" font-size="9" fill="#9fa8da" text-anchor="middle">AsyncLocal→delivery</text>
  <rect x="278" y="36" width="100" height="54" rx="8" fill="#4527a0"/>
  <text x="328" y="58" font-family="sans-serif" font-size="11" font-weight="bold" fill="#fff" text-anchor="middle">Phase 3</text>
  <text x="328" y="73" font-family="sans-serif" font-size="9.5" fill="#d1c4e9" text-anchor="middle">In-flight delivery</text>
  <text x="328" y="85" font-family="sans-serif" font-size="9" fill="#b39ddb" text-anchor="middle">baton on message</text>
  <rect x="408" y="36" width="100" height="54" rx="8" fill="#006064"/>
  <text x="458" y="58" font-family="sans-serif" font-size="11" font-weight="bold" fill="#fff" text-anchor="middle">Phase 4</text>
  <text x="458" y="73" font-family="sans-serif" font-size="9.5" fill="#b2ebf2" text-anchor="middle">Receiver dispatch</text>
  <text x="458" y="85" font-family="sans-serif" font-size="9" fill="#80deea" text-anchor="middle">delivery→AsyncLocal</text>
  <rect x="538" y="36" width="100" height="54" rx="8" fill="#1b5e20"/>
  <text x="588" y="58" font-family="sans-serif" font-size="11" font-weight="bold" fill="#fff" text-anchor="middle">Phase 5</text>
  <text x="588" y="73" font-family="sans-serif" font-size="9.5" fill="#c8e6c9" text-anchor="middle">Handler body</text>
  <text x="588" y="85" font-family="sans-serif" font-size="9" fill="#a5d6a7" text-anchor="middle">runs under user</text>
  <rect x="668" y="36" width="74" height="54" rx="8" fill="#e65100"/>
  <text x="705" y="58" font-family="sans-serif" font-size="11" font-weight="bold" fill="#fff" text-anchor="middle">Phase 6</text>
  <text x="705" y="73" font-family="sans-serif" font-size="9.5" fill="#ffe0b2" text-anchor="middle">Post / Rx</text>
  <text x="705" y="85" font-family="sans-serif" font-size="9" fill="#ffcc80" text-anchor="middle">→ Phase 2 again</text>
  <line x1="118" y1="63" x2="146" y2="63" stroke="#90a4ae" stroke-width="1.5" marker-end="url(#arr)"/>
  <line x1="248" y1="63" x2="276" y2="63" stroke="#90a4ae" stroke-width="1.5" marker-end="url(#arr)"/>
  <line x1="378" y1="63" x2="406" y2="63" stroke="#90a4ae" stroke-width="1.5" marker-end="url(#arr)"/>
  <line x1="508" y1="63" x2="536" y2="63" stroke="#90a4ae" stroke-width="1.5" marker-end="url(#arr)"/>
  <line x1="638" y1="63" x2="666" y2="63" stroke="#90a4ae" stroke-width="1.5" marker-end="url(#arr)"/>
  <path d="M705,90 L705,170 L198,170 L198,92" stroke="#e65100" stroke-width="1.5" fill="none" stroke-dasharray="5,3" marker-end="url(#arr)"/>
  <text x="452" y="186" font-family="sans-serif" font-size="9" fill="#e65100" text-anchor="middle">loop: handler posts again → baton continues</text>
  <rect x="18" y="115" width="724" height="38" rx="6" fill="none" stroke="#37474f" stroke-width="1" stroke-dasharray="4,3"/>
  <text x="68" y="129" font-family="sans-serif" font-size="8.5" fill="#546e7a" text-anchor="middle">Blazor/API</text>
  <text x="68" y="141" font-family="sans-serif" font-size="8.5" fill="#546e7a" text-anchor="middle">circuit entry</text>
  <text x="198" y="129" font-family="sans-serif" font-size="8.5" fill="#546e7a" text-anchor="middle">hub.Post /</text>
  <text x="198" y="141" font-family="sans-serif" font-size="8.5" fill="#546e7a" text-anchor="middle">meshService.*</text>
  <text x="328" y="129" font-family="sans-serif" font-size="8.5" fill="#546e7a" text-anchor="middle">ActionBlock /</text>
  <text x="328" y="141" font-family="sans-serif" font-size="8.5" fill="#546e7a" text-anchor="middle">grain / network</text>
  <text x="458" y="129" font-family="sans-serif" font-size="8.5" fill="#546e7a" text-anchor="middle">NotifyAsync /</text>
  <text x="458" y="141" font-family="sans-serif" font-size="8.5" fill="#546e7a" text-anchor="middle">HandleMessageAsync</text>
  <text x="588" y="129" font-family="sans-serif" font-size="8.5" fill="#546e7a" text-anchor="middle">AccessService</text>
  <text x="588" y="141" font-family="sans-serif" font-size="8.5" fill="#546e7a" text-anchor="middle">.Context = user</text>
  <text x="705" y="129" font-family="sans-serif" font-size="8.5" fill="#546e7a" text-anchor="middle">CarryAccessContext</text>
  <text x="705" y="141" font-family="sans-serif" font-size="8.5" fill="#546e7a" text-anchor="middle">wraps Rx hop</text>
</svg>

*The identity baton travels through six phases; Phase 6 loops back to Phase 2 whenever the handler posts further messages or starts reactive chains.*

---

## Security guarantees

The baton model exists to enforce a small set of strong security promises. Each is enforced by a specific framework primitive and verified by a specific test class — break one and the corresponding test fails loudly.

| Guarantee | How it's enforced | Violation test |
|---|---|---|
| **Identity is never lost across an async hop.** Every write is attributed to the originating user, even across Rx scheduler hops, hub-to-hub routing, and grain reactivation. | `delivery.AccessContext` is part of the message payload. Framework write primitives wrap return observables with `CarryAccessContext` so `AsyncLocal` is restored on every emission. | `SubscribeRequestIdentityRoutingTest` and `ExecuteThreadMessageTest.SubmitMessage_PersistsMessageNodes_WithUserIdentity` — every `CreatedBy` must be a user identity, never `sync/`, `mesh/`, `node/`, or `activity/`. |
| **No write is attributed to a hub address by accident.** Hub addresses are never `CreatedBy` on stored data. | `AccessService.SetContext` logs an `Error` with stack trace when a hub-shaped principal lands on `AsyncLocal`. PostPipeline reads AsyncLocal — the wrong principal can't be stamped on outgoing deliveries. | The error log itself — CI parses for `[Error] [MeshWeaver.AccessContext] SetContext: hub-shaped principal` and fails the run if any appear outside the sanctioned-init phase. |
| **Sanctioned non-user identities have minimum-necessary permissions.** A read-only hydrator can't write; an onboarding creator can't read another user's data. | Each sanctioned identity has per-NodeType access rules granting ONLY its specific operations. No wildcard ("all `sync/*` get protocol perms") — every grant is exact. | One test per sanctioned identity verifies that misuse fails with `UnauthorizedAccessException` and a meaningful message. |
| **Cross-user reads are gated at every cache hit.** The `MeshNodeStreamCache` hydrates under a sanctioned read-only identity, but every `GetStream(path)` call re-validates the requesting user's Read permission. | `MeshNodeStreamCache.GetStream` always wraps the upstream in an access gate keyed on `(path, userId)`. The cache is the hydrator; the user is the reader. | `UserAccessTests.SecurePersistence_NodeInPrivateNamespace_HiddenWithoutGrant` — caches loaded under a sanctioned identity must still return `UnauthorizedAccessException` to unauthorized callers. |
| **Fail-closed under uncertainty.** No silent fallback. | On a `User`-mode hub with no resolvable context and a non-exempt message, `UserServicePostPipeline` **fails the delivery** — `return d.Failed(reason)` — rather than delivering a null-context message that would fail closed deep in AccessControl. The "stamp hub-self as principal" fallback was removed on 2026-05-21. | Watch the `MeshWeaver.AccessContext` channel for `[Error] PostPipeline: AccessContext must never be null for an application post — no identity, no delivery.` Every occurrence is either a missing wrap (fix it) or a framework-lifecycle message that should be exempt (`[SystemMessage]`). |

The whole model rests on failure modes being **loud and tested**, not silent. The error log, the violation tests, and the fail-closed default together make a privilege-escalation regression visible the moment it's introduced.

---

## Phase-by-phase contract

### Phase 1 — Entry: authentication middleware sets AsyncLocal

Authentication happens at the platform boundary. Exactly one place per platform sets the baton:

| Platform | Where AsyncLocal gets set |
|---|---|
| Blazor circuit | `CircuitAccessHandler` — `CreateInboundActivityHandler` wraps every inbound activity in `using accessService.SwitchAccessContext(userContext)` |
| Minimal API | `UserContextMiddleware` — wraps each request in a `SetContext` scope |
| API token | `ApiTokenAuthenticationHandler` after `ValidateTokenRequest` resolves the user |
| Background timer / cron | Explicit `accessService.ImpersonateAsSystem()` at the entry point — see [Sanctioned exceptions](#sanctioned-exceptions) |
| Test base | `TestUsers.DevLogin(Mesh)` calls `SetCircuitContext(Admin)` once at fixture init |

After this phase, the entire `AsyncLocal`-respecting execution path runs under the user.

### Phase 2 — Posting: AsyncLocal → delivery.AccessContext

Any call to `hub.Post(...)`, `hub.Observe(...)`, or `meshService.CreateNode/Update/Delete/CopyNode(...)` reaches the **PostPipeline** (`MessageHubConfiguration.UserServicePostPipeline`). The decision order is:

1. If `delivery.AccessContext` is **already set** (e.g. via `PostOptions.WithAccessContext(...)`, `ImpersonateAsHub`, or `ImpersonateAsSystem` at the post site) → use it; do not overwrite.
2. Else read `accessService.Context ?? accessService.CircuitContext`; if non-null → stamp on the delivery.
3. Else, if the hub is `PostingIdentity.System` **and** the message is not exempt → stamp the well-known `system-security` identity (the routing/persistence fallback).
4. Else, if the message is not exempt → **log an Error on the `MeshWeaver.AccessContext` channel and FAIL the delivery** (`d.Failed(reason)`), short-circuiting the rest of the pipeline. `NotifyAsync` sees `State == Failed` and `ReportFailure` posts a `DeliveryFailure` back, so an awaiting `hub.Observe(...)` gets a clean `OnError`. It does **not** throw (Post is fire-and-forget from countless call sites) and does **not** deliver a null-context message.
5. Exempt messages (`[SystemMessage]`, `[CanBeIgnored]`, `DeliveryFailure`) keep their null context and are delivered normally — they carry no security-relevant payload.

The baton is now on the delivery, ready for hand-off.

> The `PostingIdentity` used here is read from **`syncPipeline.Hub.Configuration`**, the final `with`-copied configuration — not from the configuration instance the pipeline delegate was captured against, which predates any `WithPostingIdentity(...)` call.

### Phase 3 — Crossing the boundary: delivery carries the baton

`delivery.AccessContext` is part of the message payload. It survives:

- The action-block scheduler (`Dataflow.ActionBlock` → ThreadPool dispatch)
- Hub-to-hub routing (in-process via `MessageService.RouteMessageAsync`, cross-grain via `MessageHubGrain.DeliverMessage`, or remote via JSON serialisation)
- Rx schedulers (framework primitives capture into a closure and re-set on emission — see Phase 6)
- Thread-pool re-scheduling generally

> If you find a place where identity is lost during Phase 3, it's a **framework bug** — patch the carrier, not the application.

### Phase 4 — Receiver: delivery.AccessContext → AsyncLocal (beginning the next piece)

Before the handler body runs, two cooperating pieces of code set `AsyncLocal` from `delivery.AccessContext`:

- `MessageService.NotifyAsync` → `MessageHubConfiguration.UserServiceDeliveryPipeline` sets AsyncLocal for the **delivery pipeline** body.
- `MessageHub.HandleMessageAsync` sets AsyncLocal for the **rule-chain / handler dispatch** body, and `MessageHub.RestoreUserContextOnEmission` re-stamps `delivery.AccessContext` on every emission of the response observable.

Both wrap their inner work in `try/finally` so the previous value is restored when the piece finishes — the action-block thread that dispatched message N is correctly re-entrant for message N+1.

After this phase, application code runs with `AccessService.Context = delivery.AccessContext`.

#### Restoring the caller on the receiving hub

There is a **third** restore site, and it exists because it runs *before* the two above.
`AccessControlPipeline` — the `[RequiresPermission]` gate — is added with `AddDeliveryPipeline`,
and the pipeline list composes outside-in (`Aggregate`), so the gate is the **outermost** wrapper
and `UserServiceDeliveryPipeline` the innermost. At the moment the gate evaluates, Phase 4 has not
happened yet: `AccessService.Context` still holds whatever the action-block thread was left with —
typically `system-security` from the hub's own bootstrap `ImpersonateAsSystem`, or nothing at all.

That matters because the permission fold snapshots the caller on the *calling* thread
(`PermissionEvaluator.ResolveFoldServices` captures `accessService.Context ?? accessService.CircuitContext`,
because `AsyncLocal` does not flow through the Rx schedulers `cache.GetQuery` uses), and it reads
exactly two flags off that snapshot:

| Flag | What it decides |
|---|---|
| `IsApiToken` | The API-token clamp — zeroes the permission set for a Bearer context this path's live policy does not admit (`api: false`). |
| `IsHub` | The hub-credential early return — a hub reading its own vertical chain. |

So the gate restores `delivery.AccessContext` itself, before subscribing the fold. Two rules:

- **The cue is a REAL PRINCIPAL, never a payload shape.** The restore is keyed on the delivery
  carrying a context with a non-empty `ObjectId` that is not
  [hub-shaped](#debug-aid-the-hub-shape-error-log). It is deliberately *not* keyed on anything the
  caller happens to have filled in.
- **Hub-shaped ids keep the mesh-wide treatment.** A `sync/…`, `mesh/…`, `node/…`, `activity/…` or
  `portal/…` id is not a user identity and is never installed as one — the same rule
  `AccessService.SetContext`'s leak tripwire, `UserServiceDeliveryPipeline`'s `shouldStamp` and
  `MeshNodeStreamCache`'s pass-through all encode.

> 🚨 **Why this is written down: the gate's own input used to decide whether the gate ran (#2976).**
> The condition was `delivery.AccessContext is { Roles: { Count: > 0 } }` — restore only when the
> caller carries **role claims**. Its comment justified that in terms of claim-based role
> resolution, a mechanism that no longer exists (the 2026-08-05 paywall fix took claim roles out of
> node permissions; #2974 removed their last foothold). `AccessContext.Roles` is read nowhere in
> `PermissionEvaluator` — so the condition outlived its reason, and it was never the right one.
>
> The consequence was silent and permissive. Most identity providers emit no role claims, so
> `ApiToken.Roles` is normally empty; such a token reached a per-node hub with `Roles = []`, the
> restore was skipped, `capturedContext` was null, `IsApiToken` was never seen, **and the clamp did
> not run** — the Bearer delivery was evaluated as an interactive session. The exact-read path was
> never exposed (`MeshNodeStreamCache.GetStreamRaw` captures the caller itself and wraps the
> evaluation in `SwitchAccessContext`), so `api: false` held for a read that named the page and was
> skipped for every **message-routed** check against it.
>
> This is the runtime cousin of the CI rule in AGENTS.md — *a gate never tests its own inputs* —
> because "the check did not run" and "the check passed" were indistinguishable from outside: no
> exception, no log, a served read. When a condition guards whether a security decision is made,
> it must name the thing the decision needs (here: a principal to evaluate), never a field the
> decision does not read.
>
> Pinned by `RoutedApiTokenClampTest`, whose control arm is the same person, same node, same routed
> message *without* the Bearer flag — so the pin measures a capability decision rather than a
> blanket deny.

### Phase 5 — Handler runs under user identity

The handler body executes synchronously (or as a single observable chain — no `await`; see [AsynchronousCalls.md](/Doc/Architecture/AsynchronousCalls)). Every read of `AccessService.Context` returns the originating user. Every check (`securityService.HasPermission(...)`, `RlsNodeValidator.Validate(...)`) is evaluated under the right principal.

### Phase 6 — Handler posts → back to Phase 2 (chain continues)

The handler typically posts further messages or starts reactive chains. Two cases arise:

**Direct post within the synchronous body.** `hub.Post(...)` reads `AsyncLocal` → stamps the new delivery. Identity baton carries forward.

**Cold observable + Subscribe (the Rx case).** A framework write primitive returns a cold `IObservable<T>` whose side effect runs on Subscribe — but Subscribe may emit the callback on a **different thread** (an Rx scheduler) where `AsyncLocal` is wiped. The framework solves this internally via `CarryAccessContext`:

```csharp
// AccessContextCaptureExtensions.CarryAccessContext (cross-cutting wrap)
public static IObservable<T> CarryAccessContext<T>(
    this IObservable<T> source, AccessService? access, bool restoreNullCapture = false)
{
    if (access is null) return source;
    // Capture Context ONLY — never `?? CircuitContext`. PostPipeline already reads
    // `Context ?? CircuitContext` at post time, and synthesising CircuitContext here
    // would leak the Blazor circuit identity into background Subscribe paths.
    var captured = access.Context;
    if (captured is null && !restoreNullCapture) return source;
    // Each OnNext/OnError/OnCompleted runs inside a SwitchAccessContext SCOPE that is
    // disposed as the callback returns — AsyncLocal is touched only for the callback.
    return new CarryAccessContextObservable<T>(source, access, captured);
}
```

> 🚨 **Never re-implement this as `source.Do(_ => access.SetContext(captured))`.** That was the
> earlier shape and it was reverted (2026-05-22 / re-fixed 2026-05-28): `SetContext` without a
> matching restore mutates AsyncLocal on whatever thread Subscribe ran on — often the caller's —
> and leaves the captured identity live for every subsequent operation on that logical execution
> context. That is the McpUpdate user1/user2 cross-contamination bug. The scope-per-callback shape
> above is the fix; a bare `Do(...)` re-introduces the leak.

`restoreNullCapture` is the second half of the contract. The **write**-result observables
(`MeshNodeStreamHandle.Update`/`Overwrite`) pass `true`: a null capture is restored **as null**, so
the framework identity ambient on the emission thread (the stream cache's read path runs
`ImpersonateAsSystem`) cannot leak into the caller's callback and turn a nested write into a
post-as-System escalation. Read/query pipelines default to `false` — a null capture passes through
unwrapped, preserving whatever identity is ambient at emission. Flipping that default to clamp is
blocked on migrating the ops/MCP call sites that currently depend on the leaked ambient identity.

An operation assembled from several reads and writes must also preserve identity **between** its
own stages. `MeshOperations.Patch` captures the caller at the method call, establishes it when the
cold operation constructs its authoritative node read, and restores it on the read and schema
validation emissions before calling `UpdateNode`. Without those handoffs, a review agent's
`PostReview` request could land with `LastModifiedBy` missing, and the control plane correctly
refused to post an unattributed GitHub review. A real-mesh regression test constructs the patch
under System, subscribes after that scope ends under the test host's different identity, and
requires the stored writer to remain System.

This is applied by every mesh write primitive — `MeshService.CreateNode/Update/Delete/CopyNode`, `MeshNodeStreamHandle.Update`, `IMeshNodeStreamCache.Update`, and the content-file writes `hub.ImportContent(path)…Post()` / `hub.SyncContentFiles(path)…Post()` — so callers keep writing the natural shape:

```csharp
meshService.CreateNode(node).Subscribe(_ => …);   // identity preserved across the Subscribe seam
```

> **Eager capture is half the contract, and the half that is easy to forget.** A primitive that only
> wraps its result with `CarryAccessContext` still reads the ambient `AsyncLocal` when its
> `Observable.Defer` body runs — i.e. on the **subscribing** thread. The two content-import builders
> shipped that way and were the last write primitives without an eager snapshot: an import that built
> its operations under `ImpersonateAsSystem` and then drained them through a `Concat` pump had every
> node write land (those capture eagerly) and every content write failed closed for a null
> `AccessContext` (MeshWeaver.Reinsurance#46 — 412 applied, 409 refused, one call site). Snapshot the
> context where the caller calls you; pin it on the post with `o.WithAccessContext(captured)`; wrap
> the result with `CarryAccessContext`. All three, or the primitive is not identity-safe.
> Pinned by `ContentImportAccessContextTest`.

Phase 2 then happens again from the Subscribe callback's thread, under the right identity. The chain continues.

---

## Sanctioned exceptions — fine-grained, exact, controlled

Some components are the *actor*, not a proxy for a user: cache hydrators, redistributor hubs, framework bootstrapping. These are sanctioned by giving the component a **named, dedicated identity** — never an accidental hub-address-derived shape — paired with **precise access rules** that grant only what the component actually needs.

Three rules apply to every sanctioned identity:

1. **Named, dedicated identity** — e.g. `cache/mesh-node-cache`, not `mesh/xxx`. The address reflects the component's *role*, not the hub it happens to live on. Hub addresses (`mesh/xxx`, `sync/xxx`, `node/xxx`) are accidental — they describe placement, not purpose.
2. **Fine-grained permissions** — each identity is granted ONLY the specific operations it actually needs. Not "all protocol operations for `sync/*`"; rather "cache-read for `cache/mesh-node-cache` on these specific paths".
3. **Tested boundary** — every sanctioned identity has a test verifying that misuse fails. Posting a write under a read-only identity must yield `UnauthorizedAccessException`. Without this test, the sanctioning is voodoo.

### Choosing the identity for an infrastructure post (#4061)

An infrastructure post has **three** candidate identities and only one of them authorises a write to
somebody else's path. Both wrong answers were measured, each costing a build cycle, on the
post-creation announcement in `MeshExtensions.RunPostCreationHandlersObs`:

| Candidate | What it actually grants | Verdict for an infrastructure WRITE |
|---|---|---|
| nothing (the ambient `AsyncLocal`) | whatever the last stage left set | **Never.** An Rx stage is subscribed from the previous stage's completion, on a thread that scope never reached, so the identity is a property of what the persistence layer last did. The announcement rode a *sibling handler's* `ImpersonateAsSystem` scope when that scope had not been torn down yet, and rode the caller when it had — the same code path, two identities, 41 ms apart in one test run. |
| `o.ImpersonateAsHub(hub.Address)` | `Permission.Read` on the hub's OWN path and its ANCESTOR scopes, and nothing else | **Never for a write.** `PermissionEvaluator`'s hub-credential early return is guarded by `IsHubReadableScope`, so an `Update` on another node's path is not in it: the gate answers `Access denied: user 'portal/nodeops-…' lacks Update permission on '…'`. The hub credential exists for a hub syncing its OWN store, not for writing elsewhere. |
| `o.WithAccessContext(WellKnownUsers.SystemContext)` | `Permission.All` (SecurityService grants System unconditionally) | **This one**, when the write is genuinely the platform's own bookkeeping. Carried as a VALUE, so no Rx stage boundary can lose it. |

The third is only legitimate when the post is infrastructure in the strict sense — the same bar as
`ImpersonateAsSystem`. The announcement qualifies because the row is **already persisted** by the
time it is announced (the post only tells the running mesh so) and the nodes come from an
`INodePostCreationHandler` registered in `src/`, never from the request. A post carrying user data,
or acting on a user's behalf, still rides the user's identity — see the anti-patterns table below.

Pinned by `PostCreationAnnouncementContextTest`, whose negative control asserts that an ordinary
write by the creator, through the same instrument, still arrives as the **creator**.

#### 🚨 …and declaring the post's identity is only HALF of #4061 — the other half is where the ambient came from

Row 1 of that table says the announcement rode "whatever the last stage left set". It is worth being
precise about **what** left it set, because the answer is a defect of its own and fixing the post
does not fix it: the ambient was `system-security` because the **sibling handler that ran just
before** — `SpacePostCreationHandler`, writing the creator-Admin grant — opened its impersonation
with `Observable.Using` around a CROSS-HUB create. That is the latch described under "An
impersonation scope must not ESCAPE the operation it was opened for": opened on the subscribing
thread, disposed on the owning hub's response thread, never closed on the subscriber. The subscriber
is `MeshExtensions.RunPostCreationHandlersObs` — so **the whole remainder of the create ran as the
platform**, and the announcement's two measured identities were simply "the latch was still in
effect" and "it was not".

So #4061 had a symptom fix and a source fix, and both are needed:

| | |
|---|---|
| the SYMPTOM | the announcement decided against an undeclared identity → `o.WithAccessContext(WellKnownUsers.SystemContext)` (#4197) |
| the SOURCE | the grant latched `system-security` onto the create flow → `accessService.RunAsSystem(…)`, retiring `SpaceNodeType.cs` from `test/ImpersonationScopeSites.allow` |

Declaring the post's identity makes that ONE post correct. It does not make the flow correct: every
other stage composed after the grant still inherited `Permission.All` by accident, and an accidental
`Permission.All` fails in the direction that does not show up — a write silently succeeding where the
user would have been refused (#1444). **Reading a fix like #4197 as "the site is handled" is the trap
here**: the undeclared-identity row and the leaked-scope row are the same incident seen from two
ends, and the ratchet is how you find the other end (`ImpersonationScopeSites.allow` — is the
neighbouring handler on it?).

Pinned by `SpaceGrantScopeDoesNotLatchTheCreateFlowTest`, which asserts SYNCHRONOUSLY on the
subscribing thread that subscribing to the grant hands that thread back its own identity. Its
negative control runs the SAME cross-hub write through the old `Observable.Using` idiom and requires
it to latch — without that, a write that happened to complete synchronously would make the whole
assertion vacuous, since `Using` does restore correctly when the inner observable is synchronous
(`SystemScopeDoesNotEscapeTest`'s first case says so in as many words).

**One undeclared sibling is LOCATED but not measured**, and is recorded here rather than guessed at:
the create handler's OTHER announcement — the transient→Active confirmation fan-out, `hub.Post(
DataChangeRequest.Update([resultNode]), o => o.WithTarget(new Address(resultNode.Path)))` in
`MeshExtensions.CreateNode`'s subscriber — carries no identity of its own either, and it runs BEFORE
the post-creation handler that grants the creator anything. It is the same message type behind the
same `[RequiresPermission(Update)]` gate, so it is decided against whatever the persistence chain
left ambient. Nobody has measured which identity it actually arrives as, or a failure caused by it;
that measurement is the prerequisite for changing it, not a formality.

### Example 1 — `cache/mesh-node-cache` (read-only hydrator)

The `MeshNodeStreamCache` pre-loads MeshNodes from storage to serve cache hits for every user. It cannot run under a user identity because it services many. It is sanctioned via:

- **Identity**: `cache/mesh-node-cache` (single, reserved, internal-only constant).
- **Grants**: Read on the paths the cache hydrates. NOT Create, NOT Update, NOT Delete.
- **Compensating control**: every `GetStream(path)` call re-validates the *requesting user's* Read permission before returning data — the cache is the hydrator, not the gate.
- **Test**: post a `CreateNodeRequest` under `cache/mesh-node-cache` → expect `UnauthorizedAccessException("Access denied: Create permission required …")`.

If anyone else tries to impersonate `cache/mesh-node-cache` (the constant is internal to the cache assembly), they fail at AccessControl because the address grants only what the cache needs.

### Example 2 — `IsPortalIdentity` (user-node onboarding)

User onboarding is the canonical example of a hub-as-actor seat configured correctly:

- **Identity**: any address matching `portal/*` (the running portal hub's own address).
- **Grant**: `UserNodeType.WithPortalCreate` → `AddAccessRule([Create, Update], (_, userId) => IsPortalIdentity(userId))`.
- **Why it's fine**: portal hubs *are* the natural actor for onboarding — the hub identity IS the role here. No narrower seat would add safety because exactly one component class uses this code path and that class IS what `portal/*` matches.

Leave this pattern in place. The fine-grained refactor (dedicated component address, as in Example 1) applies when the hub address is **accidental** — the code happens to live on a mesh hub or sync hub but the role has nothing to do with message routing or sync streaming. When the hub IS the role, `IsXxxIdentity(hub-prefix)` is the right shape.

### Example 3 — sync stream protocol vs sync stream user-data

This is the bug to be careful about. Sync streams carry two completely different kinds of traffic:

| Traffic type | Originator | Who should be on `AccessContext` |
|---|---|---|
| `SubscribeRequest`, `UnsubscribeRequest`, `HeartBeatEvent` (protocol meta) | The sync hub itself | A dedicated identity, e.g. `protocol/sync-stream`, granted only protocol operations |
| `SetCurrentRequest` carrying a user's data binding update | The **user** behind the data binding | The user — never `sync/xxx`, never `protocol/sync-stream` |

A `SynchronizationStream.OnNext` that unconditionally stamps `ImpersonateAsHub(Hub.Address)` collapses both onto the same hub address. The receiving owner then sees `sync/xxx` for a user's edit, and `CreatedBy` on the resulting MeshNode is `sync/xxx`. That's the user-identity-disappears bug.

**Correct shape**: protocol messages stamp `protocol/sync-stream`; user-data messages carry the user via `CarryAccessContext` (no impersonation at the post site). Two message types, two code paths, two identities — never collapsed.

🚨 **A `SubscribeRequest` is an ADMISSION, so it carries the subscriber, and so does every RE-subscribe.** The owner decides Read on it. A client stream re-subscribes by itself when the owner announces the end of its half, when the change feed shows the mirror is behind, and when a frame is lost. Each re-subscribe is decided afresh. Posting those as System re-opened a person's stream for nobody in particular: a reader whose grant was deleted was served again after the owner's next recycle. Every re-subscribe now runs under the identity captured when the stream was opened (`SynchronizationStream.SubscriberContext`, applied with `RunAs`). It is never read from the ambient context of the turn that triggers it, which is often a `sync/…` address. A mirror opened with no user keeps System, and the node-stream cache keeps `cache/mesh-node-cache`. See [Access Control](/Doc/Architecture/AccessControl) → "Recovery re-subscribes as the subscriber".

### Example 4 — `system-security` (true infrastructure)

`accessService.ImpersonateAsSystem()` switches the baton to `"system-security"`, granted `Permission.All` unconditionally by `PermissionEvaluator`. Use **only** for genuine framework infrastructure with no user context AND no narrower sanctioned identity that fits — schema migration, framework-level bootstrap, internal recursive lookups inside `PermissionEvaluator` itself.

> Every `ImpersonateAsSystem` callsite is a deliberate choice to bypass all access checks. Grep for them; review each. If a narrower identity would suffice, use that instead.

### 🚨 An impersonation scope must not ESCAPE the operation it was opened for

`accessService.RunAsSystem(work)` — **not** a hand-written `Observable.Using(access.ImpersonateAsSystem, _ => work)` — at **every** site, whether the scoped observable is returned to a caller or subscribed on the spot.

The hand-written idiom is correct for the work itself and leaks in two directions at once — forwards onto what the subscriber composes, and BACKWARDS onto the thread that subscribed:

```csharp
// ❌ the scope escapes: Rx forwards OnNext to the subscriber BEFORE Using disposes its resource,
//    so the write below is CONSTRUCTED while the impersonation is still open — and the write
//    primitives eager-capture AccessService.Context when they are CALLED.
Observable.Using(access.ImpersonateAsSystem, _ => ReadGatedSource())
    .SelectMany(rows => meshService.CreateNodes(Plan(rows)));   // lands as `system-security`

// ✅ the scope covers the read and stops at its boundary
access.RunAsSystem(ReadGatedSource)
    .SelectMany(rows => meshService.CreateNodes(Plan(rows)));   // lands as the CALLER
```

Because those primitives also **re-stamp** the captured identity around their own emissions (`CarryAccessContext` — "MessageHub sets, framework primitive preserves"), a leaked System identity is not merely inherited one hop — it is **re-acquired at every hop after it**. That is how a package install wrote its home root, five copy batches and its manifest as `system-security` while `_UserActivity` — the one write on that path posted directly from the request thread rather than composed on an emission — attributed to the real user (#1444).

**It is an authorization concern, not only an audit one.** `AccessControlPipeline.HandleGetPermission` carries the scar: `SecurityService`'s bootstrap-time system scope leaked past its using-block onto the action-block thread, and trusting the ambient there returned `Permission.All` for **every** caller, anonymous included. That call site defends itself by resolving the identity explicitly; `RunAsSystem` fixes the class at the source so the next one does not have to know Rx's disposal order.

#### …and the other direction: the SUBSCRIBING thread keeps the identity (#1790)

Impersonation is an `AsyncLocal` store/restore pair, so both halves must land on ONE logical flow. `Observable.Using` runs its resource factory on the **subscribing** thread and disposes the resource when the inner observable **terminates** — for a cross-hub request/response, the owning hub's response thread. Nothing ever disposes it on the subscriber, so:

```csharp
// ❌ opens on THIS thread, closes on the hub's response thread
Observable.Using(access.ImpersonateAsSystem, _ => hub.Observe(request)).Subscribe(...);
// …everything after this line on this thread runs as system-security
```

Measured consequences, all silent:

- **The auth bootstrap.** `UserContextMiddleware.ValidateTokenViaHub` subscribes on the ASP.NET **request** thread. The latch left the request running with `Permission.All`, and `InvokeAsync`'s `existing.Email == userContext.Email` reuse branch then adopted the System context as the caller's own.
- **A script run.** `ActivityLogLogger`'s first publish is issued from the script's own thread; the latch made the rest of the script System, and a `--render` export resolved embedded areas the submitting user may not read.

`RunAsSystem` / `RunAsHub` / `RunAs` open the scope at Subscribe and close it on the way **out of that same Subscribe**. That still covers the work: everything a cold pipeline does eagerly happens inside `Subscribe` — the factory runs, the primitives eager-capture the identity, the post is stamped, and any scheduled continuation captures the `ExecutionContext` as it stands right then. A captured `ExecutionContext` is an immutable snapshot, so restoring the subscribing flow afterwards cannot un-elevate work already scheduled.

🚨 `ContainIdentity` does **not** close this half — it restores around NOTIFICATIONS, never around the Subscribe that opened the scope. Where the capture is genuinely synchronous, a plain `using` around the call **and its `Subscribe`** is equally correct (`ActivityLogLogger`).

The second half of the leak — the caller's *previous* identity being written onto the terminating thread, which is an identity **injection** into a hub action block, not a cleanup — is closed inside `AccessService` itself: a scope's restore is thread-affine, so a dispose on a flow that never carried its store writes nothing. `ImpersonationScopeSiteRatchetGuard` + `test/ImpersonationScopeSites.allow` keep the inventory of sites still written the old way from growing.

| API | Use it for |
|---|---|
| `access.RunAsSystem(work)` | A system read/write, returned to a caller or subscribed on the spot. Enters the scope at Subscribe (so the cold work is covered), LEAVES it on the way out of that Subscribe, and delivers every notification under the **subscriber's** identity. |
| `access.RunAsHub(hub, work)` | The same seal for a hub identity. |
| `access.RunAs(identity, work)` / `access.RunAs(resolver, work)` | The same seal for an explicit identity the caller carries — an export rendering as the requesting user, a Blazor view re-establishing the durable circuit user. The resolver overload reads the identity on the subscribing thread. |
| `source.ContainIdentity(access)` | Sealing an **already-composed** chain — several system calls where the caller builds on the LAST one's emission. Forward direction only. |

#### 🚨 `hub.Observe(...)` inside an Rx projection posts on the SCHEDULER's thread (#8551)

`Observe` posts **eagerly, when it is called**. A layout area that reads a file in chunks with
`chunks.ToObservable().Select(name => hub.Observe(new GetDataRequest(...), ...)).Concat()` calls it from
the projection, which runs on the scheduler's thread, where the viewer's `AsyncLocal` is gone. Every
read was refused (`AccessContext must never be null …`, 30 in 7 s on one hub) and the page showed no data.

```csharp
// ❌ the projection runs after a scheduler hop: no identity, no delivery
chunks.ToObservable().Select(name => hub.Observe(new GetDataRequest(...), o => o.WithTarget(owner))).Concat();

// ✅ capture the viewer while the area renders; open it around each cold read
var viewer = access.Context ?? access.CircuitContext;
chunks.ToObservable().Select(name => access.RunAs(viewer, () => hub.Observe(new GetDataRequest(...), o => o.WithTarget(owner)))).Concat();
```

A viewer captured as `null` stays `null` — `RunAs` invents nothing and the read is refused. Never answer this
with `ImpersonateAsSystem`: the read would then run with System's rights, not the viewer's. Pinned by
`PostPipelineAccessContextTest` (the refusal, the carried identity, the anonymous negative control).

🚨 **It never invents an identity.** What is restored is exactly what was ambient at Subscribe: a real user for a user-driven flow, `system-security` for a genuinely system-initiated one, and **nothing at all** when the subscriber had no identity — so a background worker that never had a user is not fail-closed by adopting it. The only behaviour that changes is the defect: a caller who *had* an identity, silently continuing as System.

Pinned by `SystemScopeDoesNotEscapeTest` (test/MeshWeaver.Messaging.Hub.Test), whose first case asserts the raw Rx ordering every other case rests on.

### Implementation: define + grant + test

For each sanctioned identity, you need all three:

**1. Define** an `internal const string` for the identity's name inside the component's assembly:

```csharp
// src/MeshWeaver.Hosting/MeshNodeCacheIdentity.cs
internal static class MeshNodeCacheIdentity
{
    internal const string Address = "cache/mesh-node-cache";
}
```

Keeping it `internal` means only the assembly that defines it can stamp the identity — external code cannot impersonate.

**2. Grant** precise permissions via per-NodeType access rules:

```csharp
config.AddAccessRule(
    [NodeOperation.Read],
    (_, userId) => userId == MeshNodeCacheIdentity.Address);
```

**3. Test** the boundary:

```csharp
[Fact]
public async Task MeshNodeCache_Identity_CannotWrite()
{
    using (accessService.SwitchAccessContext(new AccessContext { ObjectId = "cache/mesh-node-cache" }))
    {
        // 🚨 Materialize, not act.Should().ThrowAsync() over an Rx ToTask bridge:
        // ToTask is forbidden repo-wide (2026-08-30), and folding OnError into a
        // value keeps the ORIGINAL exception type assertable. The write is cold, so
        // the assertion's Subscribe IS the write.
        var error = await meshService.CreateNode(someNode).Take(1).Materialize()
            .Should().Match(n => n.Kind == NotificationKind.OnError);
        error.Exception.Should().BeOfType<UnauthorizedAccessException>();
        error.Exception!.Message.Should().Contain("Access denied");
    }
}
```

The triple — define / grant / test — is the contract. Without all three, the sanctioning is voodoo and the system is one change away from privilege escalation.

---

## Persistence runs as System — the persistence queue

Authorization is enforced **once, at the user-facing write** — the app handler / `stream.Update` on the owning hub's action block, where the user's identity is live and RLS gates the write. Once a change is accepted there it is **already authorized**. The durable DB write happens later, on the dedicated persistence hub (`CreatePersistenceAddress()`) inside `DataSourceWithStorage.Synchronize`, which fires on the **workspace emission scheduler** — a background thread that has **wiped** the AsyncLocal identity.

So the persistence write **must run under System**:

```csharp
protected override void Synchronize(ChangeItem<EntityStore> item) =>
    persistenceHub.InvokeAsync(async ct =>
    {
        using (accessService?.ImpersonateAsSystem())   // already authorized → durably store as System
            await UpdateAsync(item, ct);
    }, ex => { logger.LogWarning(ex, "Updating {DataSource} failed", Id); return Task.CompletedTask; });
```

If you instead let the persistence write inherit the (null) ambient context, it **fails closed** and the change is **silently dropped** — a write that "succeeded" upstream never lands. When the dropped write is an `_Activity` node, every progress reader then subscribes to a node that does not exist → a **`[ROUTE] NotFound` resubscribe storm** that wedges the partition (production outage 2026-06-17, compile + import activities). Persistence is the bottom of the stack: it stores what was already approved; it never re-gates and never fail-closes.

## Posting/redirecting to a node: do it inside `Create().Subscribe()`

A `SubscribeRequest` — or any post/redirect — to a node that **does not exist** is the root of the resubscribe-storm/wedge class. **Never advertise, subscribe, or redirect to a node path until you have proof it exists**, and the only proof is the create's own completion:

```csharp
// ✅ The node provably exists inside the Subscribe — only THEN advertise / redirect / let readers subscribe.
meshService.CreateNode(activityNode).Subscribe(
    created => { /* now stamp the path, point readers at it, redirect, … */ },
    ex => logger.LogWarning(ex, "create failed — advertise NOTHING; no reader can storm a phantom"));

// ❌ Stamp a `_Activity/compile-*` path BEFORE/without the create landing → readers subscribe
//    to a phantom node → endless [ROUTE] NotFound → wedge.
```

`RunCompile` (`NodeTypeCompilationHelpers`) is the worked example: it provision-orders the create, observes it (bounded), and stamps `LastCompilationActivityPath` **only** on the confirmed create — `null` otherwise, so no reader ever subscribes to a path that was never written. Combined with "persistence runs as System" above (so the create actually lands), there is nothing to storm.

---

## Anti-patterns (the baton drops)

| Anti-pattern | Why it's wrong | Fix |
|---|---|---|
| `OnNext` on a sync stream stamps `ImpersonateAsHub(Hub.Address)` for a user-driven update | User identity is replaced by the sync hub's address. Receiving side sees `sync/xxx`. User's writes get attributed to a hub. | Carry the user's `AccessContext` through the Rx chain via `CarryAccessContext`; post `SetCurrentRequest` with the user's identity. |
| Watcher subscriptions in hub-init code capture the hub-init `AsyncLocal` | Every later emission runs under hub identity even if a user caused the trigger. | Read identity from the **event** (e.g. `delivery.AccessContext` of the trigger message), not from the `AsyncLocal` captured at subscribe time. |
| Setting `AccessService.Context` to a hub-shaped principal (`sync/`, `mesh/`, `node/`, `activity/`, `portal/`) | These are hub addresses, not user identities. They leak into downstream writes as fake `CreatedBy`. | Only set user-shaped or `system-security` on AsyncLocal. `AccessService.SetContext` logs an error on violations. |
| Per-callsite `.PreserveAccessContext(...)` / `.Do(_ => SetContext(...))` litter | Framework primitives already handle this. Adding it at the callsite is redundant and drifts. | Remove the redundant calls. |
| `meshService.CreateNode(node, ...)` with an explicit `o.WithAccessContext(captured)` | The framework wrap already handles this implicitly. | Remove the explicit `WithAccessContext` unless you have a non-`AsyncLocal` source for the context. |
| `accessService.ImpersonateAsHub(...)` in application code | Application writes should ride the user's identity. | Propagate the user's identity correctly (default path), or use `ImpersonateAsSystem` for genuine infrastructure, or grant the hub via a per-NodeType access rule if it's truly a redistributor. |
| Catching `UnauthorizedAccessException` from a write and falling through silently | Hides denials — the root cause of the prod EventCalendar bug. | Surface the denial: empty-state the UI, navigate to AccessDenied, or rethrow. |
| A retry / re-probe that re-reads the ambient `AsyncLocal` from inside a NACK's `OnError` callback or a timer | `hub.Observe` restores the caller's identity on `OnNext` only; an `OnError` callback runs under whatever the NACK delivery carries, and the Orleans router's `ShuttingDown` NACK for a deactivating grain (`RoutingGrain.PostFailure`) carries **none**. `GetMeshNode`'s recycling re-probe did exactly this and was failed closed on `portal/reads-{meshId}` — the `hub=portal/reads-…, message=GetDataRequest, target=<page path>` family (#5227, #5231, #5232, #5431, #5433–#5435, #5438, #5439). | Capture the identity ONCE where the operation starts and pin it on every attempt with `o.WithAccessContext(caller)` — the re-probe is the same read, so it carries the same identity. Pinned by `GetMeshNodeReProbeKeepsCallerIdentityTest`. |
| A Blazor component issuing a read or write through the mesh-scoped `IMessageHub` / `IMeshService` from a lifecycle method (`OnParametersSet[Async]`, `OnInitialized`) | In a circuit scope both resolve to the ROOT MESH HUB, so a read goes out from `portal/reads-{meshId}` (a hub with no user) carrying only the AMBIENT identity. `CircuitAccessHandler` sets that `AsyncLocal` for an inbound activity and nothing else — and Blazor runs a lifecycle method in whatever render re-sets the component's parameters, including one a parent dispatched with `InvokeAsync(StateHasChanged)` from an Rx callback, which the renderer executes on the CALLER's execution context (`RendererSynchronizationContext` runs it inline when quiescent, else in a continuation of the caller's context). There the identity is null and the post is refused: `ApplicationPage`'s pre-rendered-body read produced the `hub=portal/reads-…, message=GetDataRequest, target=<page path>` line that kept recurring after the re-probe fix above (#5227, #5573). | Issue the call on the circuit's portal hub (`PortalApplication.Hub`, which `BlazorView` exposes as `Hub`): its post pipeline stamps the circuit user from `ICircuitContextAccessor.UserContext` on every post, whatever thread it runs on. Pinned in MeshWeaver.Plugins by `ApplicationPagePrerenderIdentityTest`. |
| The same read, one hop removed: a Blazor component HANDING the mesh-scoped hub to a helper that reads through it, or reading from a handler Blazor runs off an inbound activity (`OnNavigateAsync` for a `NavigateTo` issued from an Rx callback) | The line kept recurring after `ApplicationPage` was fixed (47 failed reads in six hours on the image that carried it, all `hub=portal/reads-…`, targets `Store`, `Home`, `AgenticEngineering`, `SST`, `Pricing`, `LossModelling`). Three more readers of the same shape were found: `UcrLink` (the name lookup behind every `@/…` link, `OnParametersSet`), `CreateNode`'s pre-selection, and `Routes`' public-page decision, which PASSED the root hub to `SeoResolver` from `OnNavigateAsync` — and the anonymous gate's `RedirectOnDenied` navigates from an Rx callback, so that handler ran with no identity. 🚨 A repro must WARM the path-resolution cache first: a cold `IPathResolver` answers from its query's system-scoped continuation, so the read then rides `system-security` and the old code passes. | Issue the read on `PortalApplication.Hub`, or — where the helper is built for the root hub, as `SeoResolver` is — run it inside the instance extension `accessService.RunAs(() => circuitContextAccessor.UserContext, () => work)` (the `Func<AccessContext?>` overload, which resolves the identity at subscribe) so the helper captures the circuit's identity at subscribe. Held structurally in MeshWeaver.Plugins by `ComponentReadsIssueOnThePortalHubGuard` (no component issues `GetMeshNode`/`GetMeshNodeOutcome`/`GetPreRenderedHtml` on the injected root hub; hand-offs of it are a shrink-only reviewed list), and pinned by `UcrLinkNameReadIdentityTest` and `RoutesReconnectStateTest.AnonymousNavigationStartedOffTheInboundActivity_StillLeavesTheCircuit`, each of which logs the production line verbatim on the old code. |
| An ASP.NET middleware registered BEFORE `UserContextMiddleware` that reads the mesh through the root hub | No `AccessContext` exists for the request yet, so a helper that captures the ambient identity (`SeoResolver.Resolve`) captures null and its read leaves `portal/reads-{meshId}` with none. `PublicSite.UsePublicHostRedirect` did exactly this for its "is this page public?" decision. Its fail-open turned every refusal into "not public", so the app host served public pages with `200` instead of redirecting them. This was the steady-state producer of the `hub=portal/reads-…, message=GetDataRequest, target=<space root>` line on the public instance: one refusal per synthetic-probe run, within a second of the probe's `GET /Store` on the app host (#5227). | Resolve the caller explicitly with `UserContextMiddleware.ResolveHttpCaller(http.User, services)`, the resolver for surfaces that run outside the middleware (Anonymous for an unauthenticated request), and run the read inside `accessService.RunAs(caller, () => work)`. Pinned by `PublicHostRedirectAsksAsTheStrangerTest`, which runs the DEFAULT decision over a real mesh; `PublicSiteTest` stubs the decision and could not see it. |
| A read that SERVES a viewer opened as System because the ambient identity "does not flow" there (`UserId = System` plus `ImpersonateAsSystem` around the subscribe), or a write a user TRIGGERS from a layout area wrapped in `ImpersonateAsSystem` | The missing ambient is real, but System is the wrong cure: the read bypasses row-level security and hands the viewer every node the platform can see, and the write bypasses the user's grants and stamps the audit trail with `system-security`. A deck's sibling-slide query did the first (counter, Prev/Next and Present mode listed slides the viewer may not read, and `DeckSlidesCache` shared that view across users — MeshWeaver.Plugins#2802); a claims review page did the second (MeshWeaver.Reinsurance#249). | Read as the viewer. In a layout area capture `LayoutAreaHost.ViewerContext` and install it around the subscribe with `accessService.SwitchAccessContext(viewer)` (opened and closed on the subscribing thread, never `Observable.Using`); in platform code also stamp the request (`MeshQueryRequest.ForViewer`). A cache shared across subscribers is keyed by viewer. A click action's write needs nothing at all: the click runs under the clicker's delivery and the write primitives carry it through `.Subscribe()`. Pinned by `DeckSlidesReadAsViewerTest` (core) and `SlideDeckReadAsViewerTest` (MeshWeaver.Plugins). |
| A Blazor component deciding WHO the viewer is from the ambient `AccessService.Context ?? CircuitContext` at RENDER time (a computed property the markup reads) | A render triggered from an Rx callback runs on the EMITTING flow — Blazor's dispatcher runs an `InvokeAsync` inline — so it reads the emitter's identity. An anonymous circuit has a null request `Context` (the visitor is the circuit identity only), so nothing restores it around the emission: the portal's `/` read `system-security` off a System-produced landing emission (fresh activation, Space re-import), took it for a signed-in user and bound `<LayoutArea Address="system-security">`, an area the visitor may not read, so the page showed *"Access denied: user 'Anonymous' lacks Read permission on 'system-security'"* (MeshWeaver.Plugins#2320; the node menu's twin is #6291). | Resolve the viewer ONCE, in a synchronous lifecycle method, from the durable circuit identity (`ICircuitContextAccessor.UserContext`) first, then the live AsyncLocals, and never accept a platform principal (`AccessService.IsPlatformPrincipal`) as the viewer — the portal's `PortalViewer.Resolve` (MeshWeaver.Plugins). A layout area uses `host.ViewerContext`. |
| A caller-facing read that captures "the caller" from the ambient `AccessContext` INSIDE the continuation of an earlier response | The continuation runs on the thread that delivered that response, and its identity is not the caller's. `MeshOperations.Get` tried a path with an interior unified-reference keyword (`…/Data/…`, `…/content/…`) as a unified read first and fell back to `FetchNode` in that read's continuation; `FetchNode` captured the delivering hub's principal, which the stream cache's read gate passes through, so `get` served `AccessAssignment`, `Code` and `NodeType` nodes the caller held no Read on, while `whoami` and `search` correctly denied them (#6570, found under #6564). Nothing errored and nothing was logged. | Capture the caller ONCE, synchronously, at the public entry (`MeshOperations.CaptureCaller`) and hand it down explicitly: `FetchNode(path, caller, …)` takes it as a required argument, and a read built inside a continuation subscribes under it (`ReadAs(caller, …)`). Pinned by `UngrantedGetIsNotFoundTest`, which builds the read as the caller and subscribes it under a hub principal. The sweep of the other caller-facing surfaces found the same shape four more times and fixed it the same way: the `@` autocomplete (its producers were subscribed inside the presentation screen's emission and listed nodes the caller could not read), `render_area` (the caller was captured at subscribe time, not at entry), the content-collection listing and upload (the collection lookup was posted inside the path resolution's continuation), and the Update pre-flight of `recycle`/`patch`. An `AutocompleteRequest` is a read of its target node and now requires Read there. Pinned by `CallerFacingReadsDecideForTheCallerTest` (probe per surface, each with the grant holder as positive control) and ratcheted by `CallerCapturedAtEntryGuard`, which allows an ambient identity read in those files only inside `CaptureCaller` and a few named entry prologues. |
| Reading `MeshNode.Content` from a query row | Query rows are stale and not gated per-user at the row level. | Use `workspace.GetMeshNodeStream(path)` or `IMeshNodeStreamCache.GetStream(path)` for live, access-checked content. |

---

## Debug aid: the hub-shape error log

`AccessService.SetContext` / `SetCircuitContext` log an **ERROR** with a stack trace whenever a hub-shaped principal (`sync/`, `mesh/`, `node/`, `activity/`, `portal/`) is set on `AsyncLocal`:

```
[Error] [MeshWeaver.AccessContext] SetContext: hub-shaped principal sync/xxx set as AccessContext — must never happen. Source stack: …
```

When this fires:

- **Sanctioned init / cache hydration / protocol traffic** — expected at startup; can be downgraded once the legitimate sites are audited and tagged as sanctioned.
- **Application code under user-driven flows** (layout-area renders, click actions, watcher emissions caused by user writes) — this is a bug. Trace the stack to find where the user's identity was lost upstream and apply `CarryAccessContext` at the seam.

---

## Emissions arrive as the reader

**A mesh read delivers every emission under the identity of the caller who opened it, never under the identity of the turn that produced the change.** A stream emits on whatever turn wrote: a platform install running as `system-security`, a migration, another person's edit. That turn's identity is ambient while the subscriber's callback runs. A callback that reads again therefore reads for the WRITER unless the source restores its reader first.

The shape this bites is the commonest one a layout area has: wait for content, then read.

```csharp
mesh.Query<MeshNode>(MeshQueryRequest.FromQuery($"namespace:{course} scope:children"))
    .Where(change => change.Items.Any(n => n.Id == "Intro"))
    .SelectMany(_ => mesh.Query<MeshNode>(...))   // runs inside the install's emission
```

The first read is issued while the area renders, under its viewer (`LayoutAreaHost` restores the subscriber's identity for the render). The second is issued inside the emission. Before the fix that emission arrived as `system-security` when the platform installed the course on demand, so the second read, and every read after it, ran as the platform. The person saw nodes they hold no grant on. `AreaRenderedUnderPlatformIdentityShowsOnlyTheViewersDataTest` (MeshWeaver.Graph.Test) measured it through all three read surfaces at once.

Each framework read surface now restores its reader around `OnNext`, `OnError` and `OnCompleted` (`CarryAccessContext` with the identity captured with the read):

| Surface | Reader captured | Where |
|---|---|---|
| `IMeshService.Query` (both overloads), the anonymous refusal's empty answer included | the ambient context the viewer was stamped from | `MeshService.ReaderIdentity` |
| `hub.GetQuery` / `workspace.GetQuery` (the per-user RLS filter itself runs under the reader too, because the evaluator reads the ambient `IsVirtual` / `IsApiToken`) | the context the per-user RLS filter was built for | `SyncedQueryDataSourceExtensions.WrapWithPerUserRls` |
| `GetMeshNodeStream`, own node and other nodes alike, including the late re-type a content-type registration triggers | the subscriber's `Context ?? CircuitContext` | `MeshNodeStreamHandle.Subscribe`, at the final observer |

The late re-type matters on its own. A NodeType compile registers its content type as the platform, and the registry announces it on the task pool from the registrant's execution context. A view that waited for typed content would otherwise make its next read as `system-security`. `LateContentTypeRegistrationTest.TheLateRetype_IsDeliveredUnderTheReadersIdentity_NotTheRegistrants` pins this. `DenyAnonymousSwitchTest.TheRefusalsEmptyAnswer_IsDeliveredToTheAnonymousReader_NotToTheSubscribingTurn` pins the refusal's empty answer.

🚨 **Only a person is a reader** (`AccessService.ReaderOf`): a signed-in user, an API token, or a logged-out visitor. A context with an EMPTY `ObjectId` counts too, because it is the anonymous visitor. The platform (`system-security`), a hub, and every address-shaped infrastructure identity (`cache/…`, `sync/…`, `portal/…`, …) are never restored. No ambient context leaves the stream unchanged as well. Infrastructure therefore keeps exactly the behaviour it had. The rule is load-bearing. The shared mesh-node cache hydrates every path through `MeshNodeStreamHandle` under its own read-only identity, `cache/mesh-node-cache`. When that subscription counted as a reader, every emission of the shared upstream ran its callbacks as the cache, and an identity-less subscriber that wrote inside one was refused with "user 'cache/mesh-node-cache' lacks Update permission". Prebuilt adoption broke that way in CI. The guard case `AnInfrastructureRead_NeverRunsItsCallbackAsTheCachesOwnIdentity` pins it.

🚨 **A source the framework does not own carries no reader.** That includes a view's own `Subject`, a timer, or a `Task` it converts. A view that reads inside such an emission restores its viewer itself: `source.CarryAccessContext(host.Hub.ServiceProvider, host.ViewerContext)`, or stamp the read (`MeshQueryRequest.ForViewer`). The guard's `subject` case pins that form.

Opening an area under the wrong ambient identity is a different case, and it is safe. On a portal circuit the `SubscribeRequest` carries the circuit user, because `PortalApplication.DefaultPortalConfig`'s outermost post step stamps it. The owner renders for the identity on the subscribe, not for the identity on the thread that opened the area. The guard's instrument check removes that step and shows that the render then runs as the platform, so the step is load-bearing.

## A turn inherits nothing

A hub turn runs under exactly one identity: its delivery's. It never runs under the ambient values of the flow that happened to **start the hub's drain**.

`Context` and `CircuitContext` are `AsyncLocal`s, so they travel with the `ExecutionContext`. Every `Task` captures the context of the thread that creates it. The turn pump is started from the thread that posts to an idle hub, or from the thread that completes an async turn. Without a guard, every turn that drain then trampolines through would see the starter's values, including a Blazor circuit's identity, whoever sent the message. The post pipeline falls back to `Context ?? CircuitContext`, so a turn whose delivery carries no user would post as that circuit's user.

`MessageService.ScheduleDrainOne` therefore starts the pump under `ExecutionContext.SuppressFlow()`. On a multi-user server a turn sees:

- `Context`: the delivery's user. It is null for identity-free traffic and hub principals.
- `CircuitContext`: null. A single-identity host (MAUI, the test host) still answers its standing host identity.

A post with no resolved identity is then refused, or posts as System on a System hub. It never borrows a stranger's identity. A circuit's OWN flow, such as a Blazor event handler posting directly, still resolves its circuit user: the post pipeline runs synchronously inside `Post`, on the caller's flow.

Pinned by `AHubTurnInheritsNoPreviousUsersIdentityTest` (Messaging.Hub.Test) and `AGrainHubTurnInheritsNoPreviousUsersIdentityTest` (Orleans.Test). The Orleans test covers a grain-hosted hub reached through hosted-hub routing on a co-hosted silo.

One value does flow out of a turn on purpose: `HubTurn.MessageType`, the type name of the message whose turn started the work. It is for diagnostics only. Work that a turn hands to a pool or a scheduler has lost its caller from the stack, and the name says which message started it. It carries no identity, and nothing may decide on it. Each turn sets its own name and clears it at the end; `null` means that no turn started the work. Pinned by `AHubTurnNamesItsMessageTypeTest`.

## A long-lived timer inherits nothing

The same capture happens to anything that OUTLIVES the request that created it. A `System.Threading.Timer`, and so every Rx default-scheduler timer (`Observable.Interval`, `Timer`, `Throttle`, `Delay`, `Sample`), and a started `Thread`, and so an `EventLoopScheduler`'s loop thread, capture the creating flow's `ExecutionContext` and run every later callback under it. A singleton first touched inside carol's request, or a hub-lifetime ticker started in carol's turn, then runs for the rest of its life as carol. A callback that posts without an explicit identity is stamped carol by the post pipeline, even when it is serving bob.

The rule:

- **Anything that outlives its creating request is created flow-free**, through `FlowFree` (Messaging.Hub): `FlowFree.EventLoop(name)` starts the loop thread at construction with flow suppressed; `FlowFree.Default` and `scheduler.WithoutCallerFlow()` are schedulers whose work items and timers capture nothing; `FlowFree.Create(...)` and `FlowFree.Run(...)` wrap any other construction (`new Timer`, `new Thread`, a `Task.Run` loop).
- **A callback that must act as somebody names that identity explicitly**: `ImpersonateAsSystem`, `ImpersonateAsHub`, or a caller captured from the delivery. With no identity the post is refused, which is the correct answer for work that serves nobody in particular.
- **A per-request timer needs nothing.** A timeout or a retry delay inside one request's own chain serves the same caller, so inheriting that caller is correct.

Pinned by `ALongLivedTimerNeverActsAsTheUserWhoseFlowCreatedItTest` (Messaging.Hub.Test). Its first fact measures the hazard: a raw Rx timer created in carol's turn ticks as carol. If that ever stops holding, the other facts prove nothing and must be rebuilt.

## A remote grain call carries only its envelope's identity

A delivery that crosses silos carries its identity in the envelope, `IMessageDelivery.AccessContext`, and the grain-side turn runs as exactly that. Nothing ambient on the call decides it. An Orleans `RequestContext` value is an `AsyncLocal` of the CALLING flow: it outlives the call that wrote it and rides every later grain call that flow makes. A hub drain routes many turns on one flow, and a shared emission runs many callers' continuations on one thread, so such a value can name whoever the flow carried before.

The router therefore writes no identity into `RequestContext`, and `MessageHubGrain.DeliverMessage` never reads one. It used to replace the envelope's identity with `RequestContext["UserId"]` whenever the two differed.

Pinned by `ARemoteGrainCallCarriesOnlyItsOwnIdentityTest` (Orleans.Test, two silos; every call is made from both silos, so one leg always crosses silos).

## Shared emissions arrive as the reader

A cached, replayed observable that several callers share answers all of them from ONE emission on ONE thread, for example `PartitionRegistry.GetPartition` (one `Replay(1).RefCount()` query per namespace). A continuation that writes or posts on that emission would act as whichever identity the emitting thread carries. Two rules apply:

1. **The shared source hands each caller its own view.** That view restores the caller's identity around every emission, with `CarryAccessContext(..., restoreNullCapture: true)`, so a caller with no identity continues with none.
2. **A handler that writes or posts from a continuation takes its identity from the DELIVERY**, captured once at entry, and issues those operations explicitly under it. `CodeNodeType.HandleExecuteScript` creates its Activity and posts its `SubmitCodeRequest` as the request's caller, never as the ambient identity after the partition lookup.

The process-wide node cache follows rule 1 at its public surface: `IMeshNodeStreamCache.GetStream` and `GetQuery` hand a PERSON reader (`AccessService.ReaderOf`, request or circuit identity) its own view, outside every shared stage, including the wait for an on-demand type registration. In-mesh NodeType code reads the cache directly, so the `GetMeshNodeStream` handle's wrapper does not cover it. Infrastructure and System readers keep the shared observable itself, unchanged.

Pinned by `ASharedPartitionLookupAnswersEachCallerAsItselfTest` and `ASharedNodeCacheAnswersEachReaderAsItselfTest` (Graph.Test).

**The exception is a fold that decides for a subject it is HANDED.** The permission fold and the account-lock register read their security queries through `IMeshNodeStreamCache.GetSharedQuery`, the shared entry with no reader view. They run inside platform turns (the inbound message gate, a node validator) whose `Context` can be empty while the circuit identity names a person, and a reader view would restore that person around every emission. The gate's continuation forwards the delivery it just authorised, so it then ran as that person: a portal hub's `CreateNodeRequest` reached its owner stamped as the circuit user, and the VUser rule refused it. Pinned by `ThePermissionFoldRestoresNoReaderTest` (Graph.Test).

## `IMeshNodeStreamCache.GetStream` is access-checked

Beyond ensuring writes preserve user identity, reads through the process-wide `IMeshNodeStreamCache` are also gated by the caller's effective Read permission on the path.

🚨 **The gate is evaluated LOCALLY — it does NOT post a `GetPermissionRequest` to the path's hub.** `MeshNodeStreamCache.ProbeEffectivePermissions` calls `meshHub.GetEffectivePermissions(path, userId)` (→ the static `PermissionEvaluator`) directly. Only when the result has `Permission.Read` does the gated observable forward upstream emissions; otherwise it terminates with `UnauthorizedAccessException`.

Why local, and why the hub round-trip was removed: `GetEffectivePermissions` walks the path's whole scope hierarchy — root, partition, every ancestor, the node itself — so access defined on the **main node** already covers every satellite under it ("who can read the main node can read all its satellites"). Asking for the PATH is therefore sufficient. The old probe targeted `new Address(path)`, and a satellite / cell sub-path with no hub of its own — a `{thread}/{messageId}` the GUI subscribed to that was never persisted, or a brand-new thread — routes to NotFound, so nothing answered and the probe blocked for the full 15 s timeout: the side-panel "thread won't open" spinner. **Do not reintroduce a leaf-hub permission probe on the read path.**

The caller's captured `AccessContext` is restored around the *synchronous* evaluator capture (`accessService.SwitchAccessContext(captured)`) so claim-based (Bearer-token) roles on `AccessContext.Roles` resolve — `PermissionEvaluator` snapshots `accessService.Context` on the calling thread before any Rx scheduler hop.

Per-`(path, userId)` validations are cached in-process for 30 s (the `AccessTtl` constant in `MeshNodeStreamCache.cs`). A NEW read sees a revocation within at most that window; the cache is not invalidated reactively. An OPEN read follows it: a granted read re-takes the gate's decision whenever a permission-fold input or an access commit that can reach the path lands, and a revoked reader's stream ends with the denial (see [Access Control](/Doc/Architecture/AccessControl) → "An open node-stream CACHE read follows its standing grant too"). The shared upstream is unchanged — only the returned subscriber-side observable is gated.

## A render reads as its viewer

🚨 **Every mesh read a Blazor view makes while it renders runs as the circuit's VIEWER — never as the identity that happens to be ambient on the rendering thread.**

A render can run on somebody else's turn. When the platform installs a package on demand while a person is on the page, or another person's edit re-renders a shared area, the renderer runs with THAT turn's `AccessService.Context` ambient. The mesh resolves a read's viewer from `Context ?? CircuitContext` (`IMeshService.Query`, `hub.GetQuery`, `GetMeshNodeStream`), so a read issued from `OnParametersSet` ran as `system-security` — which skips row-level security — and the person was shown nodes they hold no grant on. Re-renders driven by framework emissions — a read issued inside an emission another identity produced — are a separate half (MeshWeaver#7038); this section is about the render itself.

**The rule, by construction (MeshWeaver.Plugins, `MeshWeaver.Blazor`):**

| Where | What carries the viewer |
|---|---|
| Every `BlazorView` | `SetParametersAsync` (and `BindDataAfterParameterReset`) runs the whole parameter cycle — `OnInitialized`, `OnParametersSet`, `BindData` — under `CircuitViewer` on the hub's `AccessService`. No view has to remember it. |
| A read a view issues LATER (a debounce, an emission callback, a timer) | `ReadAsCircuitViewer(() => read)` (composes AND subscribes the read in the viewer's scope — `GetQuery` and `GetMeshNodeStream` capture their reader when CALLED), or `ForCircuitViewer(request)` to stamp the viewer on a `MeshQueryRequest`. |
| A component that is not a `BlazorView` (a routable page, a chip) | `CircuitUser.ResolveViewer(services, access)` and `MeshQueryRequest.FromQuery(query, viewer.ObjectId)`, or `CircuitUser.ReadAsViewer(hub, services, () => read)`. |

**Who the viewer is** (`CircuitUser.ResolveViewer`): the circuit's DURABLE user (`ICircuitContextAccessor.UserContext`), then `CircuitContext`, then `Context` — skipping `system-security` and every hub-shaped principal — and otherwise the **explicit Anonymous viewer**. The anonymous fallback is load-bearing: an UNSET identity is not "anonymous" to the mesh, it is "whoever is ambient", and on a platform turn that is the platform.

**A System read is never shown to a viewer on the strength of a parent read.** The chat views used to read message and delegation nodes under `ImpersonateAsSystem` because the circuit's identity was unreliable in a sync-emission scope; that showed every path a thread NAMED to anybody who could open it. They now read as the viewer, and the stream cache's gate — node-type access rules included — decides.

**And the synced-query filter is judged by the MESH hub.** `WrapWithPerUserRls` asked the CALLING hub whether row-level security was on. A portal / circuit hub carries no `EffectivePermissionsDelegate` of its own (a hub's configuration starts empty; nothing is inherited), so every `hub.GetQuery` a view opened on the portal hub returned the System-loaded snapshot UNFILTERED, whatever the reader's identity. The filter now resolves the mesh hub (`GetMeshHub()`), which carries the evaluator the owner's RLS check runs; a mesh built without RLS has none there either and stays unfiltered. Each row is decided by the SAME read-validator chain a mesh query applies (hub rule → the node type's `INodeTypeAccessRule` → the permission fold), never the scope fold alone, so a type rule's grant holds here too (`UserAccessRule` opens root User profiles to every signed-in reader). The check runs with the reader's WHOLE `AccessContext` installed (`RunAs`), because the fold also reads the ambient context's `IsVirtual` and `IsApiToken`, and a System-loaded snapshot is delivered on the platform's thread. Two fail-closed rules hold on top: a read validator that completes WITHOUT a verdict refuses the row (no verdict is not consent, the creation-validator runner's rule), and an API-token reader is admitted only where the scope chain's policy cap still carries `Api` (`PermissionEvaluator.GetApiCapability`). That is the policy half of the API-token clamp, evaluated separately from every Read grant, because the own-scope shortcut and a node type's own rule admit a row before the fold, where the clamp lives. Node-type rules that open a type to "any signed-in reader" (`UserAccessRule` for root and legacy `User/{id}` profiles, the hub-level User public-read rule, `PartitionAccessRule` for partition records) test `WellKnownUsers.IsSignedIn(context, userId)`: an authenticated id on a context that is not VIRTUAL. A logged-out visitor, named `Anonymous` or carrying a per-visitor id, reads such a node only through an explicit grant to Anonymous (`WellKnownUsers.FallbackSubject`). That grant is also the supported way to publish a profile or a partition record to visitors.

**Guarded by** `SyncedQueryOnAHubWithoutAnEvaluatorIsFilteredTest` (core, `test/MeshWeaver.Graph.Test`) and `RenderOnPlatformTurnShowsOnlyTheViewersDataTest` (MeshWeaver.Plugins, `MeshWeaver.Blazor.Graph.Test`): a view rendered inside `ImpersonateAsSystem` for a stranger shows the lobby and never the vault, through the base-class probe (all three read shapes), `MeshNodeCollectionView` and `CatalogPage`; a keeper with Read sees the vault through the same render, and a logged-out circuit sees neither.

## `GetPermissionRequest` contract

`GetPermissionRequest` still exists as a message — it is how a *caller* asks a specific per-node hub what it grants (the test helper `PermissionTestExtensions`, and the request-time pipeline). It is simply no longer what the stream cache uses.

```csharp
public record GetPermissionRequest : IRequest<GetPermissionResponse>;
public record GetPermissionResponse(Permission Permissions);
```

The request carries no path — the receiving hub answers for **its own path**. Callers route the request to the per-node hub at the path they care about; routing decides which hub responds. The handler (`AccessControlPipeline.HandleGetPermission`) resolves the per-hub-scoped `PermissionEvaluator` and evaluates it against the caller's `delivery.AccessContext`.

---

## Worked example — Blazor data binding → SyncStream → owner update

Walking through all six phases with a concrete scenario:

1. **Phase 1.** User logs in. `CircuitAccessHandler` sets `accessService.CircuitContext = user` for the circuit's lifetime. Each inbound circuit activity wraps the dispatched callback in `using SwitchAccessContext(user)` so `AsyncLocal` is set per-render too.

2. **Phase 5** (inside a layout area render). The user edits a text field bound to `JsonPointerReference("$.title")`. The binding pushes the new value into a `SynchronizationStream<MyContent>`.

3. **Phase 6** (Rx hop). The stream's `OnNext` fires. The Rx scheduler's thread has wiped `AsyncLocal` — but the stream's subscribe-time wrap captured `user` into a closure (via `CarryAccessContext` on the cold pipeline that fed `OnNext`). Before posting `SetCurrentRequest`, `AsyncLocal` is restored to `user`.

4. **Phase 2.** `Hub.Post(new SetCurrentRequest(value), o => …)` reaches PostPipeline → reads `AsyncLocal` → stamps `delivery.AccessContext = user`. No `ImpersonateAsHub`.

5. **Phase 3.** Delivery travels to the owner hub.

6. **Phase 4.** Owner hub's `MessageHub.HandleMessageAsync` reads `delivery.AccessContext` → `SetContext(user)` → runs `HandleSetCurrent`.

7. **Phase 5.** `HandleSetCurrent` writes through the owner-side data layer. `AccessControlPipeline` validates that `user` has Update on the path. `CreatedBy` / `LastModifiedBy` on the resulting MeshNode rows is `user`.

If step 3 had stamped `ImpersonateAsHub(Hub.Address)` instead of carrying `user`, step 4 would set `AsyncLocal` to `sync/xxx` (caught by the error log), step 5 would validate `sync/xxx` (no grant configured) and either deny or — if a misconfigured rule grants it — attribute the write to the sync hub. That's precisely the bug this model is designed to prevent.

---

## Related docs

- @../AuthorizeAsCallerExecuteAsSystem — control-plane operations: explicit authorization as the caller, at the request write and before execution; execution as System.
- @../AsyncLocalAcrossHops — the general rule behind this page: an `AsyncLocal` write made inside an `async` method is discarded on return, and a scheduler hop starts from a context where your slot was never set.
- @../AsynchronousCalls — reactive end-to-end patterns; `AccessContext` rides for free through framework primitives.
- @../CqrsAndContentAccess — `GetStream` is access-checked; details the TTL cache and `GetPermissionRequest` handshake.
- @../AccessControl — `IsPortalIdentity` and the per-NodeType access-rule pattern used to sanction hub-shaped principals.
- @../../GUI/DataBinding — Blazor views can receive `OnError(UnauthorizedAccessException)` from `IMeshNodeStreamCache.GetStream` when a user's access is revoked.
- @../ActivityControlPlane — operations as scripts: `RequestedX` triggers and status-machine semantics; cross-references this doc for the security model.
- @../LogonActions — per-user work at logon, and the worked case for "thread the identity through rather than impersonate": the actions touch the user's own nodes, so they run as that user via `RunAs(identity, …)` — never `Observable.Using(ImpersonateAsSystem, …)`, whose store and restore land on different threads.
