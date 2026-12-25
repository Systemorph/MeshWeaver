---
nodeType: Markdown
name: Router Traffic Detection
category: Architecture
description: The ROUTER_TRAFFIC detector has two sites — the receiving hub, which names the two addresses, and the origin, which names the call site. Why the receiver-side line alone could not close an issue in four re-filings and 41,087 lines, what each site can and cannot see, the three seams a violating caller hops onto and why they are not interchangeable, why a SUBSCRIPTION is one violation reported as three, and why the two ratchets that hold those seams derive their denominators — one from the framework's own handler registrations, one from the receivers the code has already declared router-capable — instead of listing anything.
icon: /static/NodeTypeIcons/box.svg
---

# Router Traffic Detection

The root mesh hub is the mesh's **router**. Work executed on its action block competes with routing
itself: a burst of node CRUD there starves real `SubscribeRequest` traffic and the whole portal
wedges (prod 2026-06-11 — *"11× CreateOrUpdateNodeRequest + 3× CreateNodeRequest@mesh/&lt;self&gt;
stale &gt;60s while real user SubscribeRequests starved"*). `ROUTER_TRAFFIC` is the **detector** that
names deliveries with the router at one end. It never blocks anything: every violating path must
keep working while it is migrated, and must stay visible, because the failure is silent until it is
catastrophic.

The rule itself is a pure predicate — `RouterTrafficRule.RoleOf(targetType, senderType, message,
isResponse)` — pinned in `RouterTrafficRuleTest`. It is evaluated at **two** sites.

## The two sites

| | receiver — `ROUTER_TRAFFIC:` | origin — `ROUTER_TRAFFIC ORIGIN:` |
|---|---|---|
| where | `MessageHub.DeliverMessage`, on the hub the delivery is addressed to | `MessageHub.Post`, on the hub that created it |
| answers | *that* the rule was broken, and between which two addresses | *who* broke it — the posting stack |
| message type | the payload as it ARRIVED — `RawJson` once it has crossed a silo | the real CLR type, always |
| sees a violation posted by another process | yes | no |
| sees a target-less self-post | no (a self-post never reaches `DeliverMessage`) | no (deliberately — see below) |
| volume | one line per (role, type) per hub — scales with the number of hubs that SEE the traffic | one line per (role, type) per hub — one hub, so ~2 lines per process |

Both dedup on `(role, message type)` for the hub's lifetime, in separate dictionaries, so neither
can mute the other.

## Why the origin site exists

> 🚨 **A detector that says a rule was broken but not by whom cannot close the issue it opens.**

The receiver-side line carries two addresses and nothing else. A stack captured there is the routing
machinery, not the code that made the mistake — and the payload type does not help either, because a
delivery that crossed a silo arrives packed, so the honest report is `RawJson`.

That is not a theoretical cost. On the control instance the same finding was filed as
[#1113](https://github.com/Systemorph/MeshWeaver/issues/1113),
[#1121](https://github.com/Systemorph/MeshWeaver/issues/1121),
[#1136](https://github.com/Systemorph/MeshWeaver/issues/1136) and
[#1140](https://github.com/Systemorph/MeshWeaver/issues/1140), ran to **41,087 lines** between
2026-08-10 and 2026-09-12, and every pass over it ended at the same place: two addresses, several
candidate call sites, no way to choose between them. The production pair was

```
RawJson has the mesh hub as sender          (sender: mesh/6CuC…, target: Admin/_LogIncident/cb33ad…)
CreateNodeResponse has the mesh hub as target (sender: Admin/_LogIncident/cb33ad…, target: mesh/6CuC…)
```

— which every one of `MeshService.CreateNode`, the post-creation `DataChangeRequest`, and a direct
`hub.Observe(new CreateNodeRequest(…))` produces identically.

**The origin line prints the frames.** For #1140's shape that is two extra lines per process, against
tens of thousands from the receiver side (whose count scales with the number of per-node hubs that
see the traffic, not with the number of call sites).

## What neither site sees, and why

**A target-less self-post.** A delivery with no target is handled by the posting hub and never
leaves it, so *"the mesh hub is an end of this delivery"* is trivially true of it and says nothing.
The receiver side draws that boundary structurally — a self-post never reaches `DeliverMessage` —
and the origin side draws it explicitly, because reporting it fires on every mesh hub's own
`InitializeHubRequest`, on every boot. A line that appears on every boot is the kind that gets muted,
taking the real ones with it.

The class that goes with it — WORK self-posted on the router, e.g. a target-less `CreateNodeRequest`
executing on the router's block — is a different symptom with its own instruments:
`MeshExtensions.NodeOperationTarget`, which stops it being posted, and the turn-loop snapshot, which
measures the block. It was never covered by `ROUTER_TRAFFIC` at either site.

**Routing's own traffic.** A `HeartBeatEvent` is routing liveness. A response the router posts while
not also being the target is the undeliverable-mail NACK (`RoutingServiceBase.PostNotFound` /
`NackRouteFailure` post their `DeliveryFailure` from the mesh hub via `ResponseFor`, so its sender is
honestly `mesh/{id}`). Both are excluded by the shared predicate, at both sites.

**The bounce of an answer the router posted.** A NACK inherits the verdict of the delivery it is
about. The routing layer NACKs an undeliverable delivery to that delivery's *sender*, so when an
answer the router itself posted cannot be delivered, the notice is posted by the router and addressed
at it: `sender AND target`. The predicate reads a response addressed at the router as proof that the
router *issued a request*, and for this one shape the inference is false — the delivery that failed
was an answer, which the paragraph above already excludes. The first production reading with the
failed delivery named ([#5713](https://github.com/Systemorph/MeshWeaver/issues/5713), 2026-10-10)
was exactly that: `NACK of DeleteNodeResponse, mesh/… -> Store: "Host is shutting down, cannot route
to Store"`. `HandleDeleteNodeRequest` answers its caller from the mesh hub on purpose — the handling
per-node hub may be gone by the time the cascade completes — and that answer bounced off a stopping
host. The line named `OrleansRoutingService.SendDeliveryFailure`, where there is no call site to move
and no seam that applies. `RouterTrafficRule.IsNackOfAnAnswerTheRouterPosted` excludes it at both
sites: a `DeliveryFailure` whose failed delivery came from the mesh hub, was addressed to another hub,
and carried a request-id correlation. Deliberately narrow — the bounce of a *request* the router
posted is still reported (that post is a violation, and its bounce is often the only sighting of it),
and so is the bounce of anything addressed at the router.

**A delivery the receiver correlates BY ITS SENDER.** A message implementing
`ICorrelatedBySender` is excluded wherever the detector can still SEE its type — see the scope note
below, which is narrower than it looks. The claim it carries is about the RECEIVER: some
earlier delivery already told that receiver to remember this sender, and this one is only meaningful
against that memory — so re-posting it from an off-router hub, the one change that would silence the
report, is precisely what breaks the pairing.

There is exactly one implementer, and it is the residue #4487 deliberately left behind (#4489, split
from #1140): the `UnsubscribeRequest` posted by `JsonSynchronizationStream.CreateExternalClient`'s
release disposable. Every other site in that class could adopt an issuing seam, because the seams are
the identity function for a non-router caller and the sender there is incidental. Here it is not:

- the release and the `SubscribeRequest` it pairs with are posted from the **same** `workspace.Hub`
  (the subscribe at `postSubscribeRequest`, the release in the disposable), and the owner's
  per-subscriber stream is keyed on the subscriber that opened it — so hopping **only** the
  unsubscribe leaves the owner holding a subscription opened by one hub and released by another;
- hopping **both** changes `SubscribeRequest.Identity`, which is what the owner's access check reads.
  That path's failure mode is documented at the call site: a wiped `AccessContext` fails closed, the
  owner denies the subscribe, the consumer re-opens, and the result is a denied-subscribe flood.

So the recorded decision is that a `mesh/{id}` sender on this release is **correct**, not a violation
awaiting a fix, and the detector should stop demanding a change nobody may make. Reporting it is the
shape that trains people to mute the channel.

🚨 **"Correct" here means *correct relative to its subscribe* — never "the router may be a
subscriber".** #4614 is the same family read one level out, and it shows what the move actually is:
the pair is not hopped post-by-post at all, it moves when the WORKSPACE the stream is opened on
moves, because `IWorkspace` is `AddScoped` and therefore belongs to one hub. `StreamSubscribingHub()`
does exactly that, and it keeps every property this section demands — the subscribe and its release
still leave from the same hub, so the owner's per-subscriber bookkeeping still pairs; and
`SubscribeRequest.Identity` is unaffected, because it is an explicit argument
(`MintSubscribeRequest(streamId, reference, identityForSubscribe)`) resolved from the mesh-wide
`AccessService` singleton, not read off the posting hub. What was never available is hopping the
subscribe ALONE onto a seam whose hub cannot receive the fan-out, which is what the origin line's
generic advice would have done.

🚨 **Scope: this reaches the ORIGIN site, and the receiver site only for a delivery that never left
the process.** `ReportRouterTraffic` runs at the top of `DeliverMessage` (`MessageHub.cs:2007`),
*before* `RouteMessageAsync` unpacks — and a cross-hub delivery arrives packed, so at that point its
`Message` is `RawJson` and no message-typed exclusion can match it. Measured on the control instance the same day
this was written, the two lines are exactly that pair:

```
ROUTER_TRAFFIC ORIGIN: DisposeRequest was POSTED with the mesh hub as sender   ← typed
ROUTER_TRAFFIC:        RawJson has the mesh hub as sender                      ← packed
```

So the release's ORIGIN line — the one #4489's evidence names, and the one that names a call site an
engineer could act on — stops. A receiver-side `RawJson` line may still print for the same delivery.
That is **not** a gap this exclusion opened: it is a property of every cross-hub delivery, it names
no message type and no call site, and narrowing it is a different change about where the receiver
detector runs relative to unpacking. Carrying the claim in the envelope instead was considered and
rejected here: it would put a detector concern into the wire format for one message.

🚨 **Why a marker on the message rather than an allow-file line.** The exclusion travels with the
contract, so a rename cannot silently detach it, and it is visible where the decision applies rather
than in a file nobody reads at the call site. The cost is that a marker on the *wrong* message would
silence a real violation with no report to notice — so it is pinned from both ends:
`RouterTrafficRuleTest.AnOrdinaryMessageInTheSamePositions_IsStillReported` keeps the predicate
narrow, and `AnUnsubscribeIsCorrelatedByItsSenderTest` pins which message carries the claim **and**
that `SubscribeRequest` deliberately does not. Silencing both halves of the pair would remove the
detector's view of subscription traffic entirely; if that is ever wanted it is a second decision with
its own argument, not a side effect of this one.

**A routing HOP.** `HierarchicalRouting` sends every hosted hub's non-local delivery UP via
`parentHub.DeliverMessage(delivery)`, and for essentially every hub in the process that parent is the
root mesh hub. Keying the rule on the RECEIVING hub's address rather than the delivery's own ends
made the router's ordinary forwarding look like the router doing work — "validate a token + read a
node" alone emitted five lines. The ends are always the **delivery's**: `delivery.Target` and
`delivery.Sender`, never `Address`.

## The fix at a violating call site

Three seams, all in `MeshExtensions`, all the identity function for any hub that is not the router —
so adopting one is a no-op everywhere except where it matters:

| you are about to | hop onto |
|---|---|
| post a node-lifecycle request (`CreateNodeRequest`, `DeleteNodeRequest`, `MoveNodeRequest`, `CopyNodeRequest`, an upsert) | `hub.NodeOperationIssuingHub()` → `portal/nodeops-{meshId}` |
| issue a one-shot node READ | `hub.ReadIssuingHub()` → `portal/reads-{meshId}` |
| SUBSCRIBE to a remote synchronization stream (`workspace.GetRemoteStream(...)`) | `hub.StreamSubscribingHub().GetWorkspace()` → `portal/streams-{meshId}` |

🚨 **They are not interchangeable, and picking the wrong one is silent.** `portal/reads-{meshId}`
deliberately registers NO handlers, which is what makes it the right mailbox for a bounded reply and
the WRONG hub for a subscription: it carries no `RouteStreamMessage` route and hosts no
`sync/{streamId}` sub-hub, so an owner's fan-out addressed there arrives nowhere. `portal/nodeops-`
would receive it, and then queue every frame behind every write in the mesh (#2901). The third seam
exists because a subscriber has to be a real, data-wired actor — the shape `MeshNodeStreamCache`'s
own `cache/{meshId}` hub has had all along.

🚨 **The ORIGIN line prints this table, and for one release it printed two thirds of it (#4697).**
The third seam arrived with #4614; the two `src/` matchers in `RouterOriginScan` learned it and the
runtime line did not, because nothing compared them. That is worse than stale text: the line is read
by the incident bot as well as by people, so **#4697 was auto-filed off it and reproduced the
two-seam advice verbatim as its own "probable cause"** — a wrong remedy manufactured into a
production issue. Anyone who had followed it for a subscription would have hopped onto
`ReadIssuingHub()` and lost the data *together with the reports*, the one failure mode a detector
must never have. The seam vocabulary is now written **once**
(`RouterOriginScan.SeamNames`), both matchers are built from it, and
`RouterOriginAdviceNamesEverySeamGuard` reds until the printed advice names every seam registered
there. What that does not buy is omniscience — a fourth seam nobody registers is invisible to all
three.

🚨 **The remedy is ROLE-DEPENDENT, and `"target"` is TWO populations with OPPOSITE fixes.** The line
names the role it is reporting. `"sender"` means *this post left the router* and the call site is
what moves, onto one of the three seams. `"target"` means the delivery was **addressed at** the
router, and that covers both of:

| the target was | who is at fault | the fix |
|---|---|---|
| **chosen** by this call site — it posted work AT `mesh/{id}` | the call site | address the owning node: `MeshExtensions.NodeOperationTarget()` |
| **read off** an incoming request or subscription — `request.Subscriber`, `ResponseFor(delivery)` | whoever SUBSCRIBED or REQUESTED | move that hub; the frame named here is the innocent answering half |

`RouterTrafficRule.RoleOf` says so itself, in the `isResponse` remark: *"real work SENT TO the router
is still reported at request time via the `target` role"*. **Nothing at the detector separates the
two** — a `DataChangedEvent` fan-out carries no request-id, so `isResponse` is not that
discriminator — which is exactly why the line hands the reader the question rather than a verdict:
at the call site, "did I choose this address or echo it back?" is answered in one look.
`"sender AND target"` means both halves apply.

#4697 is the second row: it named `JsonSynchronizationStream.cs:1588`, an owner fanning out to
`request.Subscriber`, while the defect was one hub away in `MeshOperations.RenderResolvedArea` and
#4622 had already fixed it. 🚨 **The first draft of this very section asserted the second row for
every `target` line** — the identical over-generalisation, pointed the other way, and it would have
sent anyone holding a genuine posted-AT-the-router report hunting a subscriber that does not exist
(caught by Copilot on #4712). A remedy stated more confidently than the evidence supports is the
defect this page is about, and writing the page is not an exemption from it.

The hop is needed on the **sender**, not only on the target. `hub.NodeOperationTarget()` puts the
request's destination off the router; it does nothing about where the request came FROM, and the
`"sender"` role is reported on the request and the `"target"` role on its reply. `MeshService` hops
both (`IssuingHub` + `NodeOperationTarget`) and is the reference shape.

The callers that need it are the ones holding the **DI-injected `IMessageHub`**, which in the mesh's
root container IS the router: mesh-singleton services and `IHostedService`s — the plugin-catalog boot
services, the log-incident ingest and its control plane, the content importers, one-shot
`GetMeshNode` reads. A GUI click action, a layout area or an MCP session hub already holds a
non-router hub and is unaffected either way.

### What enforces them

The seams are opt-in — nothing in the type system makes a caller reach for one — so each is held by
a **ratchet that may only shrink**:

| tree | guard | keys on | allow file | seeded |
|---|---|---|---|---|
| `src/` | `RouterAsNodeOperationOriginRatchetGuard` | the MESSAGE | `test/RouterNodeOperationOriginSites.allow` | 1 |
| `src/` | `RouterAsRouterCapableReceiverRatchetGuard` | the RECEIVER | `test/RouterCapableReceiverOriginSites.allow` | 0 |
| `test/` | `RouterAsTestRequestOriginRatchetGuard` | the receiving hub | `test/RouterRequestOriginSites.allow` | 3 |

Both `src/` guards read the tree through **one shared matcher** (`RouterOriginScan`): what a call's
receiver is, what it targets, and whether the receiver is a seam. Two implementations of that would
be two sets of evasion holes to find, and the spellings it closes were measured on a review round,
not guessed.

The `src/` guard matches an `.Observe(…)`/`.Post(…)` whose first argument is a **lifecycle message**,
built inline **or** hoisted into a local first, and reads the receiver as an expression rather than
as preceding text. Both tolerances were measured over the tree, not guessed: of the 33 sites it
matches, a construction-anchored scan would miss **7** (every verb of `MeshService`, the reference
implementation, plus the copy helper's hoisted request), and a receiver test that accepted only the
literal `NodeOperationIssuingHub()` text would misclassify the **11** that hoist the seam into a
local or a cached property.

#### The denominator is DERIVED, and that is the point (#4463)

> 🚨 **A list of message types is the same trap one level along.** The guard's first version carried
> a literal list of six node-CRUD names. `DisposeRequest` — a teardown, the most router-hostile
> lifecycle message there is — was not on it, so when `MeshOperations.RecycleCore` posted one
> straight off the DI-injected hub, **only the runtime ORIGIN detector saw it**
> ([#4463](https://github.com/Systemorph/MeshWeaver/issues/4463), measured on the control instance
> 2026-09-16 01:10:13Z). Adding one more name would have bought exactly one more message.

So the guard now **reads its denominator out of production** instead of restating it. A message is
lifecycle when the framework itself registers a lifecycle handler for it, and there are exactly two
such registrations:

| family | read from | today |
|---|---|---|
| hub lifecycle | every `Register<T>(…)` in **`MessageHub`'s constructor** — what a hub answers *because it is a hub* | `DisposeRequest`, `ShutdownRequest`, `PingRequest`, `InitializeHubRequest` |
| node lifecycle | every `.WithHandler<T>(…)` in **`MeshExtensions.WithNodeOperationHandlers`** — what the off-router node-CRUD execution hub answers | `CreateNodeRequest`, `CreateNodesRequest`, `CreateOrUpdateNodeRequest`, `DeleteNodeRequest`, `ValidateDeleteRequest`, `MoveNodeRequest`, `CopyNodeRequest` |

This is a *rule* rather than a *list* because **you cannot add a lifecycle message without passing
through one of those two registrations** — a handler is what makes a message lifecycle in the first
place. A marker attribute, or a name in a test, can be forgotten; a handler cannot, because without
one the message does nothing. On its first run the derivation picked up `ValidateDeleteRequest`,
which the hand-written list had already missed.

The exclusions are sourced the same way: the derived verbs are filtered through **`RouterTrafficRule`
itself**, the pure predicate both runtime sites evaluate, so `HeartBeatEvent` — which
`WithNodeOperationHandlers` also registers, and which the rule calls routing's own liveness — leaves
the denominator automatically, and a future exclusion added there is inherited rather than copied.
Every derived name must also resolve to a real type, so a rename or a move **reddens the guard
instead of silently shrinking what it measures**. That half is a separate test, and it fails on its
own: when the derivation was deliberately broken in rehearsal the ratchet went *green* over 25 sites
with `DisposeRequest` unguarded, and only the derivation test went red.

**One structural exclusion: a self-directed hub-lifecycle post** — no target, or
`o.WithTarget(thatHub.Address)` — is out of the denominator, and not because the detector is quiet
about it. It is because **the remedy does not apply**: the seam's whole effect is to issue the
delivery from a *different* hub, which for a self-directed teardown would send it to the wrong hub
and change what is torn down. `NodeTypeRebindWatcher`, the stale-build convergence, the overlay
self-heal and `LayoutAreaHost`'s own `InitializeHubRequest` are the four sites this covers. The NODE
family is deliberately *not* excluded this way: a target-less `CreateNodeRequest` on the router is
the literal prod 2026-06-11 wedge, and the seam does fix it by moving execution onto the
node-operation hub's block.

Over `src/` this yields **29 lifecycle post sites in the denominator**, 4 self-directed ones
excluded, and one allowed violation (the `#981` entry below).

**Adopting the seam is never a behaviour change**, which is what lets this be a rule rather than a
judgement call: `NodeOperationIssuingHub` returns the hub unchanged unless its address type is the
mesh type. A site already off the router is byte-for-byte unaffected; a site that is not is
corrected.

#### The other denominator: the RECEIVER, not the message (#1140)

> 🚨 **A message-keyed denominator can only ever see the LIFECYCLE SLICE of any one receiver, and
> the seam is a property of the HUB.** #4463 proved in production that `MeshOperations`' `hub` field
> is the router — `ROUTER_TRAFFIC ORIGIN: DisposeRequest was POSTED with the mesh hub as sender …
> at MeshWeaver.AI.MeshOperations+<>c__DisplayClass95_0.<RecycleCore>b__3`. #4477 hopped that one
> line, because `DisposeRequest` was the one message on that field the ratchet above could see.
> **Five sibling exchanges on the identical field kept posting as `mesh/{id}`** — three
> content-collection reads, the UCR read and the script dispatch — and one class over,
> `MeshNodeEditor.Move` hopped (a lifecycle verb) while the `DataChangeRequest` in
> `MeshNodeEditor.Update`, ten lines above it on the same field, did not.

So the second guard asks a different question of the same tree: **once a file has DECLARED a hub
reference router-capable, no other targeted post in that file may still leave from the bare
reference.** The declaration is the seam call itself — `X.NodeOperationIssuingHub()` or
`X.ReadIssuingHub()` — which is the author's own statement, in production code, that `X` can be the
router: both seams are the identity function for every other hub, so nobody writes one about a
reference that cannot be. That makes this denominator derived rather than listed for the same reason
the lifecycle one is: **you cannot adopt the seam for one message on a hub without making the
statement**, and it is SELF-EXTENDING — the moment a new file's first site is hopped, every sibling
post on that reference joins the denominator.

The same structural exclusion applies, for the same reason: a post naming no target, or naming only
the receiver's own address, is out because the remedy would misdeliver it. Over `src/` this yields
**20 in-scope deliveries in 9 declaring files, all 20 through a seam**, two self-directed and one on
an unrelated receiver. Both halves — the ratchet and the derivation — are separate tests, because
when the derivation was deliberately broken in rehearsal the ratchet went **green over a tree
carrying an unguarded site** and only the derivation reddened.

**What neither guard sees, stated rather than implied.** A file that has never hopped anything
declares nothing, so its posts are invisible to the receiver guard exactly as a non-lifecycle
message is invisible to the message one. Between them they cover every lifecycle message anywhere,
plus every message on a receiver already known to reach the router. A brand-new mesh-singleton
posting non-lifecycle work is still uncovered, and for that the instrument is the runtime
`ROUTER_TRAFFIC ORIGIN` line — which since #4463 names the call site, so it is a five-minute
question rather than a month-long one.

> **#1140's own hypothesis was wrong, and its bulk was something else again.** Its stated cause —
> "portal hubs not assigning their own address" — was never the mechanism; its evidence is
> receiver-side, where a routed payload arrives packed, so its type list is mostly the honest but
> useless `RawJson`; and the bulk of its 41,091 lines was the HOP mis-keying, fixed by keying the
> rule on the delivery's own ends, plus the per-node-hub CRUD whose target fell back to `mesh/{id}`,
> fixed by `NodeOperationExecutionHub`. What remained when those were removed is what this section
> is about, and it reproduces: driving `MeshNodeEditor.Update` from the root hub with the fix
> reverted emits the issue's pair byte for byte —
> `RawJson has the mesh hub as sender (sender: mesh/…, target: TestData/RouterTrafficEditorProbe)`
> followed by `DataChangeResponse … target: mesh/…`.
>
> **One named residue was left open by that change and has since been RESOLVED —
> [#4489](https://github.com/Systemorph/MeshWeaver/issues/4489).** `JsonSynchronizationStream` posts
> `new UnsubscribeRequest(reduced.StreamId)` on its own `hub`. That file declares no router-capable
> receiver (it calls no seam), so it is outside this denominator, and `UnsubscribeRequest` is not a
> lifecycle message, so it is outside the other one — **neither ratchet sees it**, and the
> instrument that named it was the runtime origin line. Hopping it would not have been a no-op
> either: it would change which hub the unsubscribe ORIGINATES from, which the owner's
> per-subscriber bookkeeping reads, while the SUBSCRIBE that pairs with it came from the same hub.
>
> That correlation question was answered rather than routed around: the sender is **correct**, and
> the detector stops asking for a change nobody may make. See *"A delivery the receiver correlates
> BY ITS SENDER"* above for the argument, the `ICorrelatedBySender` marker that carries it, and the
> scope note on which of the two sites it actually reaches.

The one seeded `src/` entry is not debt: it is the #981 self-targeted inner create inside the
`CreateOrUpdateNodeRequest` **handler**, posted on and handled by the hub whose turn loop already
owns the upsert. A self-post is deliberately reported by neither detector site (above), so hopping
it would move the inner create off the hub that is mid-upsert and buy nothing. It stays an explicit
allowance rather than joining the self-directed exclusion, because that exclusion is for HUB
lifecycle only — a target-less node CRUD post on the router is the wedge, not a benign self-post.

### A SUBSCRIPTION is one violation seen from both ends (#4614 / #4615 / #4617)

> 🚨 **Three tickets, one delivery family, and two of the three name a call site that can never be
> the fix.** On 2026-09-17 12:58:47Z a single `Fabrikam/CompanyProfile` render on the control instance
> filed three ORIGIN reports within the same second:
>
> ```
> SubscribeRequest  … as sender (sender: mesh/q8f5…, target: Fabrikam/CompanyProfile)   #4614
> SubscribeAck      … as target (sender: Fabrikam/CompanyProfile, target: mesh/q8f5…)   #4615
> StreamEndedEvent  … as target (sender: Fabrikam/CompanyProfile, target: mesh/q8f5…)   #4617
> ```

The second and third are the OWNER answering the first. `CreateSynchronizationStream` acks with
`ResponseFor(delivery)` and fans out with `WithTarget(request.Subscriber)`, and
`request.Subscriber` **is** `delivery.Sender` — so `SubscribeAck`, every `DataChangedEvent`,
`StreamErrorEvent` and the `StreamEndedEvent` announcement are all addressed at whatever hub posted
the subscribe. There is nothing to hop at those three call sites: a reply goes where the request
came from, by definition. **The sender of the `SubscribeRequest` is the only address in the family a
caller chooses, and choosing it silences every report in it at once.**

And that sender is load-bearing in a second way, which is why the remedy the origin line *suggests*
would have been a regression rather than a fix. `CreateExternalClient` posts from the outer `hub`
on purpose — the comment at the call site says so — because that address is also the hub HOSTING
the `sync/{streamId}` sub-hub the owner's frames must be routed to by `RouteStreamMessage`. Move the
sender to `portal/reads-{meshId}` and the reports stop while the data stops with them.

**Which hub a subscription opens on is decided by `hub.GetWorkspace()`, not by a post** — a
workspace is registered `AddScoped`, so it belongs to the hub whose provider resolved it. That is
why neither `src/` ratchet can see this class: `SubscribeRequest` is not a lifecycle message, so the
message-keyed denominator excludes it, and the receiver-keyed guard reads `.Post`/`.Observe` call
sites, of which this is none. The instrument that named it was the runtime ORIGIN line, and the
runtime pin is `RouterTrafficOnNodeCreateFromTheRootHubTest.ARenderAreaIssuedFromTheRootMeshHub_NeverSubscribesAsTheRouter`
— reverted in rehearsal it reproduces all three production shapes in one run, including #4617's
sibling incident `f6c4de9d08505308` down to the frame
(`<CreateSynchronizationStream>b__9 (JsonSynchronizationStream.cs:1588)`).

The one caller in `src/` was `MeshOperations.RenderResolvedArea` — the `render_area` MCP verb and
every agent-driven page preview. Every other `GetWorkspace()` use on that facade goes through
`GetMeshNodeStream`, which is off the router by construction (the process-wide `cache/{meshId}` hub).

### The two callers this rule was written from

`MeshOperations.RecycleCore` (the Recycle tool / Compile button) and
`HubRecycleExtensions.RecycleNode` (the framework's one recycle surface) both post their
`DisposeRequest` through `hub.NodeOperationIssuingHub()`. The second had no production sighting; it
is hopped because it is a **public extension on `IMessageHub`**, so its documented rule — "the caller
holds a hub that outlives the target" — constrains who *should* call it, not who *can*. The seam is
the identity function for every documented caller, so adopting it costs them nothing and removes the
undocumented one.

> 🚨 **A known residual on `RecycleNode`, stated rather than assumed.** Its wait works by queue
> order: the read is issued after the dispose, so it lands behind it *at the target*. That holds
> because both deliveries leave the **same** hub — for every documented caller both seams are the
> identity function. A **root-hub** caller, the one this class's rule already excludes, hops to two
> different off-router hubs (`portal/nodeops-{meshId}` and `portal/reads-{meshId}`) whose action
> blocks are independent, so the read can in principle be answered by the still-live hub and
> `RecycleNode` emits before a fresh activation. That is **not** a cost of adopting the seam: before
> it, a root-hub caller posted the dispose from `mesh/{id}` and the read from `portal/reads-{meshId}`
> — two hubs then as well, with the router on an end of the teardown besides. Closing it properly
> means an explicit disposal-completion barrier instead of relying on queue order, which is a
> different change with its own design.

### A request/response READ neither ratchet can see (#5900, #5620)

`AutocompleteRequest` and `GetDataRequest` are neither lifecycle messages nor posted on a field the
code has declared router-capable, so both `src/` ratchets are blind to them by construction, and the
runtime ORIGIN line is the only instrument that names them. Three production sightings were of this
class and each had its own call site:

| call site | message | fix |
|---|---|---|
| `ChatCompletionOrchestrator.SendAutocompleteRequest` (#5900) | `AutocompleteRequest` / `AutocompleteResponse` | `hub.ReadIssuingHub().Observe(…)` |
| `ContentIndexingObserver.RegisterCollection` (MeshWeaver.Plugins, #5620) | `GetDataRequest` / `GetDataResponse` | `hub.ReadIssuingHub()` (Plugins#2355) |
| `ProviderCredentialSeed.Write` (#5747) | `SaveMeshNodeRequest` | `hub.NodeOperationIssuingHub()` |

The first is the common shape: a service registered **scoped** (`TryAddScoped<IChatCompletionOrchestrator>`)
is resolved from the root container, where its injected `IMessageHub` IS the router. "Scoped" does
not mean "per hub" once the root provider does the resolving. The same sweep hopped two more scoped
read issuers of the same shape, `HubStreamProviderFactory` (keyed-scoped) and
`UnifiedReferenceAutocompleteProvider`'s delegated per-node request. Neither has a production
sighting, and the seam is the identity function for every hub that is not the router.

The orchestrator also moved from `Post` then `Observe(delivery)` to the pre-registering
`Observe(request, …)`. The old ordering registered the response subject after the post, so a warm
node hub's sub-millisecond reply could arrive before the subject existed and be dropped.

### A read whose TARGET defaulted to the router (#5937)

The fourth sighting of the class is different in kind. `MeshOperations.TryResolveUnifiedPath` used
the read seam CONDITIONALLY: `ReadIssuingHub()` when the resolved target was another hub, and the
bare `hub` when the target was `hub.Address`, because a self-directed read cannot be hopped. Yet
production (memex, five pods, 2026-10-01..06) kept logging
`GetDataRequest was POSTED with the mesh hub as sender AND target` from it, with the echo
`GetDataResponse … sender AND target` from `DataExtensions.HandleGetDataRequest`. Those came from
the bare branch. A unified path with no address part (`content/x.md`, `schema/`, `layoutAreas/`,
typically from an agent chat with no context) fell back to the facade's own `hub.Address`, so the
target equalled the sender. For the agent surface that hub is the router, so the read was a
self-read on the router. The self-directed exclusion (the seam would misdeliver it) kept both
`src/` ratchets blind to it by construction.

Hopping cannot fix that shape: moving only the sender leaves the router as the target, and
`portal/reads-{meshId}` registers no handlers, so it cannot answer in its place. The defect is the
default. The router is not a node and owns nothing a unified path can name. Measured from the root
hub before the fix, it answered `content/…` with "collection not found", `data/` with `null`,
`layoutAreas/` with `[]` and `schema/` with the bare `MeshNode` schema that every node's own
`{node}/schema/MeshNode` also returns. So a unified read whose resolved target is a mesh-typed
address is now answered without any delivery, and the answer names the shape to use instead:
`Error: '…' names no node — a unified path is '{nodePath}/…'`. A per-node, session or portal
facade keeps its own-hub meaning, because the check is on the target's address type.

### A hosted service declares its hub by what it IS (#5937 sweep)

`EventSubscriptionRunner` (an `IHostedService`) observed its `ExecuteScriptRequest` directly off
its injected hub, so the script's reply came back addressed to `mesh/{id}`. No guard saw it,
because the file had never called a seam and so declared nothing. A hosted service is always
resolved from the root container, so its `IMessageHub` is the router whether or not the code says
so. `RouterAsRouterCapableReceiverRatchetGuard` now treats every `IMessageHub` a hosted-service
file holds as declared, which brings every such service into the denominator. On the tree this
change landed on, every counted site goes through a seam. The same sweep moved `OutOfBandContentTransfer`'s
collection-config read from `NodeOperationIssuingHub()` to `ReadIssuingHub()`. It is a bounded
read, and on the node-CRUD execution hub its reply waited behind the bulk import it runs inside.
What remains uncovered is a plain `AddSingleton` service handed the root hub. For that case the
runtime ORIGIN line is still the instrument.

### A seam's own FALLBACK was the router (#7136)

`GetMeshNodeOutcome` already issued on `ReadIssuingHub()`, and production still logged
`GetDataRequest was POSTED with the mesh hub as sender` from its `Issue()`. The seam was
`MeshReadHub() ?? hub`, and `MeshReadHub()` returns `null` once the mesh is past
`DisposeHostedHubs`: it refuses to materialise a hub during disposal. In that window the fallback
handed the router back, so any mesh-singleton that read a node through the root hub while hosted
hubs were going down posted from `mesh/{id}`. No `src/` ratchet sees this either: the call site is
correct, and only a run level makes it wrong.

There is no off-router hub left to hop onto in that window, so moving the post cannot fix it. The
read is not issued at all. `MeshExtensions.TryReadIssuingHub()` is the seam without the fallback and
answers `null` there. `GetMeshNodeOutcome` (and so `GetMeshNode`) settles the read
`Unavailable`, carrying an `ObjectDisposedException` that names the mesh's run level.
`Unavailable` means "could not be read" and says nothing about whether the node exists, which is
the truth. `ReadIssuingHub()` keeps its fallback for its other callers. A caller that can settle
without posting should take `TryReadIssuingHub()`.

### A hub handed on inside a context, and a subscription no post shows (#10103, #10150)

Two more shapes the ratchets could not see:

- **`context.Hub` of a logon action.** `LogonActionRunner` is a singleton, so the hub it hands every
  `ILogonAction` is the router. `AnnounceSignInLogonAction` posted `UserSignedIn` straight off it to
  every registered subscriber. It now posts from `NodeOperationIssuingHub()`, and the receiver guard
  treats `{context}.Hub` in a logon action as declared router-capable.
- **`hub.GetWorkspace().GetRemoteStream(…)` in a helper.** The missing-page check in
  MeshWeaver.Plugins (#10103) took its hub as a parameter and opened a layout-area stream on it, so the
  router became the subscriber. `NoRemoteStreamIsOpenedOnAHubWithoutTheSubscribingSeam` now requires
  `StreamSubscribingHub()` in front of every such chain in `src/`, written inline: a seam's result held in
  a local first is reported too. The one exception is
  `LayoutExtensions.GetControlStream(this IMessageHub, …)`, whose assembly sits below the seam's: its
  caller hops.

MeshWeaver.Plugins holds the same rule with `scripts/check-router-origins.py`: every targeted post,
request and remote stream there names a seam or is one of a reviewed, shrink-only list.

**A telemetry report names the message type and the role, not the call site.** An instance's error digest
carries the log template, never its values. The two router templates are the one exception: the names of
the message type and of the role stand in place of their placeholders
([Instance Telemetry](/Doc/Architecture/InstanceTelemetry)), so two sites that post different types are two
signatures. Two sites that post the SAME type in the same role still share one, and a receiver report of a
routed delivery reads `RawJson`, so take the type from the ORIGIN report. An instance on an older build
sends one signature for every ORIGIN report and one for every receiver report, whatever the message was,
and two such reports are not shown to have the same cause. When it updates, that old signature goes silent
because it was split, which is no evidence of a fix.

In a deployment of several processes, one request and its answer give each process one ORIGIN and one
receiver line, and so does a one-way post handled in the process that sent it: the count does not
separate them. The instance's own log line names the frame.

## Reading a report

`ROUTER_TRAFFIC ORIGIN:` prints up to twelve frames, with `MessageHub`'s own plumbing dropped off the
top so the first line is the caller. Read it as a normal stack: the first frame outside the framework
is the site to fix.

**A NACK names the delivery it is about.** When the posted message is a `DeliveryFailure`, its
`{MessageType}` reads `DeliveryFailure (NACK of <failed type>, <sender> -> <target>: "<reason>")`, and
the once-per-hub de-duplication is keyed on the failed type as well as the role. A delivery that
reached the routing service is already packaged, so the failed type is read from its `RawJson`
payload's `$type`. The reason is JSON-quoted, because a router failure carries an exception message
whose line breaks would otherwise forge a continuation record in the log pipeline. Every undeliverable
message is the same `DeliveryFailure`, so a line keyed and printed by that type alone kept the first
failed delivery per hub and named none of it ([#5713](https://github.com/Systemorph/MeshWeaver/issues/5713)):
the `sender AND target` NACK in that issue could not say which router post had failed. The NACK's call
site (`SendDeliveryFailure`) is the innocent answering half; the post to fix is the one that sent the
failed message, which the line now names. Pinned by
`RouterTrafficOnNodeCreateFromTheRootHubTest.TwoNacksAboutDifferentFailedMessages_EachNameTheFailedDelivery`.
That holds for the bounce of a *request*. When the failed delivery is an *answer* the router posted,
there is no post to fix and the line is not written at all — see "The bounce of an answer the router
posted" above, pinned by
`RouterTrafficOnNodeCreateFromTheRootHubTest.TheBounceOfAnAnswerTheRouterPosted_IsNotReported_ButTheBounceOfItsRequestIs`
for the origin line and by
`TheReceiverSide_DoesNotReportTheBounceOfAnAnswerTheRouterPosted_ButReportsTheBounceOfItsRequest`
for the receiver line, which carries the NACK's own type and so cannot be read off the first test.

The receiver-side line stays, unchanged, and is still the only one that can see a violation posted by
another process.

## Pinned by

- `RouterTrafficRuleTest` — the predicate, over every combination of ends.
- `RouterTrafficDetectorTest` — the receiver site over a real hub hierarchy: a HOP must be silent,
  and both genuine end roles must still fire.
- `RouterTrafficOnNodeCreateFromTheRootHubTest` — the create seam (`IMeshService.CreateNode` issued
  from the root hub keeps the router off both ends) plus the origin site's call-site attribution,
  each with its own positive control in the same fixture. It also carries the two RECYCLE surfaces
  driven from the ROOT hub — `MeshOperations.Recycle` and `HubRecycleExtensions.RecycleNode`. Those
  exist because **every other test of both verbs drives them through a session or client hub, where
  the seam is the identity function**, so a revert to `hub.Post` would leave the whole existing
  recycle suite green. Reverted in rehearsal, they reproduce #4463's production line byte for byte,
  down to the frame: `at MeshWeaver.AI.MeshOperations+<>c__DisplayClass95_0.<RecycleCore>b__3`.
  Each asserts a positive anchor first (`status=Recycled`; the node coming back), because the verb
  answers a refusal *without posting anything*, and "no router traffic" is trivially true of an
  operation that never ran. The same fixture also carries the NON-lifecycle case —
  `MeshNodeEditor.Update` driven from the root hub — which is the one that reproduces #1140's own
  pair rather than #4463's. 🚨 Its first draft drove `MeshOperations.Patch` instead and **passed
  with the fix reverted**: `Patch` persists through `mesh.UpdateNode`, and the two private methods
  that did post a `DataChangeRequest`/`PatchDataRequest` to a node hub
  (`UpdateViaDataChange`, `PatchViaDataRequest`) were reachable from nowhere in the repo. They are
  deleted rather than hopped — a router-issuing shape sitting in dead code is a loaded gun for
  whoever wires it up next, and hopping it would have been decoration that reads like a fix.
- `RouterTrafficOnNodeCreateFromTheRootHubTest.ARenderAreaIssuedFromTheRootMeshHub_NeverSubscribesAsTheRouter`
  — the SUBSCRIPTION family (#4614/#4615/#4617), in the same fixture and for the same reason: every
  other test of `RenderArea` drives it through a session or client hub, where the seam is the
  identity function. Reverted in rehearsal it emits all three production shapes in one run —
  `SubscribeRequest` as sender, `SubscribeAck` as target, `DataChangedEvent` as target from
  `JsonSynchronizationStream.cs:1588` — which is also the measurement that the three tickets are one
  defect rather than three. Its positive anchor is a parsed `{areas, …}` frame, because the verb
  answers `"Not found: …"` / `"Error: …"` without opening any stream and its budget gate faults
  before subscribing, so silence would otherwise be trivially true.
- `RouterTrafficOnNodeCreateFromTheRootHubTest.AnAutocompleteIssuedFromTheRootMeshHub_NeverPutsTheRouterOnEitherEnd`
  — the chat `@` autocomplete resolved from the root provider, the production shape of #5900.
  Reverted in rehearsal it reproduces both production lines down to the frame:
  `ChatCompletionOrchestrator…<SendAutocompleteRequest>b__0 (ChatCompletionOrchestrator.cs:503)` as
  sender and `DataExtensions.PostAutocompleteResponse (DataExtensions.cs:4768)` as target.
- `RouterTrafficOnNodeCreateFromTheRootHubTest.AnAddressLessUnifiedPathReadFromTheRootMeshHub_NeverPutsTheRouterOnEitherEnd`
  — #5937, for `content/readme.md`, `schema/`, `data/`, `layoutAreas/` and `/schema/` from the root
  hub. With the check disabled, all five reproduce both production lines down to the frame
  (`DataExtensions.cs:3446` on the answering half). Its companion
  `ANodeAddressedUnifiedPathReadFromTheRootMeshHub_IsAnsweredOffTheRouter` keeps the addressed read
  working and off the router.
- `NodeReadDuringMeshTeardownLeavesTheRouterOffTest` — #7136. A hosted hub's disposal action
  issues `GetMeshNodeOutcome` on the root hub while the mesh disposes its hosted hubs. The test
  asserts that the read ran inside that window, that no `GetDataRequest` origin line names the
  router as sender, and that the read settled `Unavailable`. Against the pre-fix seam it reports
  the production line from `GetMeshNodeOutcome`'s `Issue()`.
- `EverySeam_IsTheIdentityFunction_ForAHubThatIsNotTheRouter` — the premise all three seams rest on,
  plus the half that matters for the third: `StreamSubscribingHub()` must not resolve to
  `ReadIssuingHub()`'s hub, because that one registers no handlers and could never deliver a
  fan-out.
- `RouterTrafficOnNodeCreateFromTheRootHubTest.ASignInAnnouncement_ReachesItsSubscriberWithoutTheRouterAsSender`
  — #10150: the sign-in announcement, run by the runner the root container resolves.
- `RouterAsNodeOperationOriginRatchetGuard` — the message-keyed `src/` ratchet, in two tests that
  fail independently: one asserts no new router-issued lifecycle site, the other asserts that the
  denominator was actually DERIVED (both families non-empty, every derived name resolving to a real
  type, `HeartBeatEvent` dropped by `RouterTrafficRule` rather than by a literal). The second exists
  because a broken derivation makes the first go green over an unguarded tree.
- `RouterAsRouterCapableReceiverRatchetGuard` — the receiver-keyed `src/` ratchet, in the same two
  halves and for the same reason. Its classifier half plants the exact PRE-FIX spelling of the two
  sites it was written from (a sibling exchange on `MeshOperations`' proven-router field, and the
  write beside `MeshNodeEditor`'s hopped `Move`), so a regression names the defect rather than
  moving a count; its production half additionally requires the denominator to be non-empty and the
  bare-declared-receiver branch to be REACHABLE against `src/`, because that is the only branch it
  can ever fail on.

## See also

- [Asynchronous Calls](../AsynchronousCalls) — the no-`await` rulebook the seams live inside
- [Actor Model](../ActorModel) — why work on the router's block starves routing
- [Data Access Patterns](../DataAccessPatterns) — which API to reach for instead
- [Debugging Message Flow](../DebuggingMessageFlow) — when a message disappears rather than misaddresses
