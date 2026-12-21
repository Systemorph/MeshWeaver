---
Name: Webhook Inbox
Category: Architecture
Description: The generic webhook inbox — POST /api/hooks/{target} stores any external service's delivery verbatim as a WebhookEvent node under {target}/_Inbox. Fail-closed on a config allowlist, target-node existence and — for a target that declares one — a GitHub-style HMAC the endpoint checks itself, so a mismatched secret answers 401 instead of a green 2xx nobody could see through.
Icon: <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M22 12h-6l-2 3h-4l-2-3H2"/><path d="M5.45 5.11 2 12v6a2 2 0 0 0 2 2h16a2 2 0 0 0 2-2v-6l-3.45-6.89A2 2 0 0 0 16.76 4H7.24a2 2 0 0 0-1.79 1.11z"/></svg>
---

# Webhook Inbox

External services (Stripe, GitHub, …) notify a MeshWeaver portal by HTTP POST — they cannot
authenticate as a mesh user, and their payloads are integration-specific. The webhook inbox is the
ONE generic bridge: it stores each delivery **verbatim** as a mesh node and leaves every
integration-specific concern — above all signature verification — to the consuming plugin. No
payment (or other integration) code ever lands in the portal.

## The endpoint

`POST /api/hooks/{target}` (anonymous — see `WebhookInboxEndpoints` in `Memex.Portal.Shared`)
stores the delivery as a `WebhookEvent` node at `{target}/_Inbox/{id}`:

- **`Body`** — the raw request body, verbatim: the exact bytes an HMAC signature was computed
  over.
- **`Headers`** — the request headers, minus credentials (`Authorization`, `Cookie`, … are never
  persisted). Signature headers (`Stripe-Signature`, `X-Hub-Signature-256`, …) survive verbatim.
- **`ContentType`**, **`ReceivedAt`**.

## Fail-closed, three times

1. **The allowlist.** Only targets listed in configuration accept deliveries; everything else is
   404 (no detail leaks about which paths exist):

   ```json
   { "WebhookInbox": { "Targets": [ "Store/Payments" ] } }
   ```

2. **The owner must exist.** A satellite must anchor under a real node — an ownerless satellite
   NotFound-storms the router — so a delivery to an allowlisted path whose node does not exist is
   refused too.

3. **The signature, when the target declares one** — see below. A target that declares no
   `SecretConfigKey` keeps the original contract and is stored unverified.

Bodies over 1 MB are refused with 413. The event is written under the System identity (the
anonymous caller has no write access anywhere; the allowlist is the authorization to *store* —
never to *act*).

## The consumer's contract

A plugin that receives webhooks:

1. Ships the **target node** (e.g. `Store/Payments`) and documents its endpoint URL
   (`{portal}/api/hooks/Store/Payments`).
2. **Watches its inbox** with a live children query over `{target}/_Inbox` from its hub
   initialization, processing strictly one event at a time. **The endpoint wakes that hub**: once a delivery is committed it pings the
   target's address (`WebhookInbox.WakeOwner`), which activates the owner's hub — a committed `_Inbox`
   satellite alone activates nothing, so before this a verified delivery waited until somebody
   opened the node (MeshWeaver.Plugins#5435: 140 benchmark runs queued overnight). The wake is
   fire-and-forget and bounded (30 s); the sender's answer never waits on it, and a failed wake
   changes nothing — the delivery is stored and is drained at the owner's next activation.
3. **Verifies authenticity itself** over the stored raw `Body` + `Headers` — e.g. Stripe's
   `t=…,v1=…` HMAC-SHA256 with the endpoint's signing secret. Only a verified event authorizes an
   action. A consumer whose target declares a `SecretConfigKey` has already been verified at the
   endpoint, and still re-verifies: the endpoint's check is what makes a drifted secret VISIBLE to
   the sender, not a replacement for the consumer's own gate.
4. **Deletes processed (and unverifiable) events** — a poison event must never loop; unprocessed
   events replay naturally on the next start, so every action taken from an event must be
   idempotent.

**A consumer may list by origin (#9031).** The store stamps two queryable fields on every
`WebhookEvent`: `origin` — `github` when the delivery carried a non-blank `X-GitHub-Event`, `direct` otherwise
(a fleet sender's signed envelope, a Stripe event) — and `gitHubEvent`, that header's kind trimmed
and lowercased (`check_run`). A query cannot filter on `headers`, so a consumer that serves its
direct deliveries ahead of a large organisation-event backlog lists them with
`path:{target}/_Inbox scope:children content.origin:direct` instead of scanning the newest page.
Both fields are null on a delivery stored before they existed; a consumer that filters on them keeps
a fallback until those have drained.

## 🚨 What a 2xx proves — and what it used to hide (#3312)

**A 2xx from this endpoint used to mean "I stored bytes", never "a consumer accepted them".** That
was an honest answer for a deliberately dumb inbox, but two callers read it as acceptance, and one
of them is the platform's own release path:

- `main-cd.yml` → `notify-platform-update` signs the platform-build fact with
  `secrets.PLATFORM_WEBHOOK_SECRET`;
- `node-repo-publish-bake.yml` → `register-publication` signs the publication record with the
  caller's `webhook-secret`.

Both are verified against the control instance's `Hosting:PlatformWebhookSecret` — but that
happened in the Hosting plugin's watcher, **after** the POST had already answered. So from CI three
states existed and only two were distinguishable:

| state | what CI saw | what actually happened |
|---|---|---|
| secret correct | 2xx, job green | record stored, dependents notified |
| secret **mismatched** | **2xx, job green** | the watcher dropped every delivery as unverifiable; nobody notified |
| secret empty | RED, named | caught at the caller — fixed in #3311 |

The empty case was found precisely because it failed **closed**. The mismatch failed **open** and was
byte-identical to success, so it could persist indefinitely while every dependent quietly fell back
to its schedule poll — the same consequence #3311 fixed, with nothing anywhere going red.

### The fix: a target may declare how it is authenticated

A target entry MAY name the configuration key holding its shared secret. The declaration rides on
the allowlist entry itself — a configuration section carries both a value and children — so the
record that makes a target reachable is the record that says how it is authenticated, and the two
cannot drift:

```yaml
WebhookInbox__Targets__0: "Hosting/PlatformBuilds"
WebhookInbox__Targets__0__SecretConfigKey: "Hosting:PlatformWebhookSecret"
```

It names a **key**, never a secret value: nothing here belongs in a ConfigMap, and a secret pasted
in by mistake resolves to no key and refuses everything rather than leaking.

🚨 **The declaration is paired with a SLOT, and slot `__0` is not the same target on every
deployment.** The instance that receives platform builds renders
`webhookInboxTargets: ["Store/Payments", "Hosting/PlatformBuilds"]` from its `Hosting/Deployment`
record — so *its* `__0` is **Stripe**, and the platform target is `__1`. A blanket default would
demand `X-Hub-Signature-256` from Stripe, which signs `Stripe-Signature`, and 401 every payment
delivery. The chart therefore renders both slots' declarations **empty**, and each instance sets
its own on the index that actually carries the target — in the same record that sets the slot
(`extraPortalConfig` on the `Hosting/Deployment` record, which `HelmValues` projects onto
`config.memex_portal`). Set the target and its declaration in one change, never separately.

When a target declares one, the endpoint verifies `X-Hub-Signature-256` over the raw body **before
anything is stored**:

| outcome | status | meaning |
|---|---|---|
| verifies | 200, `{"status":"accepted","signature":"verified"}` | stored, and the HMAC was checked |
| absent / malformed / does not verify | **401** | nothing stored — the state that used to be a green 2xx |
| the declared key is empty on this instance | **500** | nothing stored — OUR misconfiguration, deliberately not 401 |
| no declaration | 200, `{"status":"accepted","signature":"not-required"}` | stored unverified — the dumb contract, below |

That order is contract: target first (an unlisted path answers 404 without revealing whether it is
signed), size next (an oversized body is refused before it is hashed), signature last and always
before the node is created. A delivery that fails to verify must leave **nothing** behind — otherwise
the fix has only moved the silent drop from the consumer into the store.

Everything else keeps the dumb contract. Schemes this endpoint does not speak — Stripe's
`t=…,v1=…` — declare no key and are still verified by the consuming plugin over the verbatim stored
body, so no integration-specific code lands in the portal.

### Why the body carries the verdict too

`"verified"` and `"not-required"` are both 200, and they mean very different things to a sender that
signed. The second says this instance declares no `SecretConfigKey` for the target, so the signature
was never looked at. Without that distinction, "we verify now" would degrade silently back to "we
used to verify" the day a chart value goes missing — the same shape as the bug, one level up.

### How a publishing lane judges that answer

Both lanes — `main-cd.yml`'s *Did the inbox VERIFY the build fact?* and
`node-repo-publish-bake.yml`'s *Did the inbox VERIFY the publication record?* — read the **body**,
not the status, in a step of their own. There are **three** answers, and only one is a
misconfiguration:

| the answer carries | what it means | the lane |
|---|---|---|
| `"signature":"verified"` | this instance checked the HMAC we just sent | passes, silently |
| `"signature":"not-required"` | it ran the verdict code and declares no `SecretConfigKey` for this target — our signature was never looked at | **`::error::` + `exit 1`** |
| no `signature` field at all | it cannot answer: the instance predates the verdict body and returns a bare `200` | warns (core lane) / echoes (satellite lane) |

🚨 **The third row is the one that is easy to get wrong, and getting it wrong is worse than having
no check.** The first form of these steps tested for the single string `verified` and reported
*everything else* as `not-required`, so the **absence** of a verdict was printed as a verdict — and
named the wrong fix. Measured on 2026-09-06 (core CD run `34039122957`, the notify job at 14:44:39Z
and the satellite bake leg at 15:16:47Z): the control instance answered `200` with an **empty body**
on both lanes, because it still runs the pre-verdict endpoint, and both lanes told the reader to
provision a chart key on a pod that could not have read one.

### What makes `not-required` a misconfiguration and an absent verdict not

**The expectation is the act of signing** — there is no flag, no input and no opt-out, because a
"verification expected" knob is a skip-trapdoor by another name. Both lanes ALWAYS sign:
`main-cd.yml`'s `preflight` asserts `PLATFORM_WEBHOOK_SECRET`, the satellite lane's POST step fails
RED without `webhook-secret`, and both always send `X-Hub-Signature-256`. So inside these lanes a
`not-required` answer is a **broken pair**: the sender's secret is doing nothing, and a drifted one
would be as invisible as it was before the verdict existed. The fix is one key on the receiving
instance's record, and the error message names it.

The legitimate `not-required` case is a target with an **unsigned sender** — Stripe on
`Store/Payments`, which signs `Stripe-Signature`; GitHub on its own target — and neither of these
steps ever runs against one. A target cannot be moved into that category silently: doing so means
removing the lane's secret, at which point the POST step fails first, naming what to provision.

An absent verdict is not a receiver declining to verify; it is a receiver that **cannot answer**
because it has not rolled the endpoint yet. That half arrives by `helm upgrade` from the private
`Systemorph/Memex` env folders, never through self-update (which is a `set image`), so failing on it
would red every promoted build until a roll no repository here controls happens.

**The escalation therefore arms itself.** The moment a receiver answers a verdict at all, the
`not-required` branch becomes reachable and fatal — nothing has to be remembered, switched on, or
re-decided. An unrecognised verdict word is fatal too: this step judges the receiver's own word, so
a word it does not know is not a pass.

`InboxSignatureVerdictGuard` lifts each step's script verbatim out of its workflow and RUNS it
against synthetic answers, because a substring assertion cannot tell "classifies three states" from
"classifies two and guesses" — which is precisely the defect that shipped. That is also why both
steps read their response file through `RESP="${RESP:-/tmp/resp}"`.

### Register is not persist: the declaration has already been lost once

`SecretConfigKey` is not a field on `DeploymentContent` — it can only ride in the free-form
`extraPortalConfig` bag. And a `Hosting/Deployment` record is **git-synced**: the control instance's
lives in the private deployments repository as `mesh/Deployments/<id>.json`, so an edit made
on the *live node* that is not committed there is reverted by the next sync. Measured on that
record's own version history:

| version | when (UTC) | by | `WebhookInbox__Targets__1__SecretConfigKey` |
|---|---|---|---|
| 25 | 2026-09-05 07:42 | a person, on the live node | `Hosting:PlatformWebhookSecret` |
| 26 | 2026-09-05 09:24 | `system-security` | **gone** — every other key in the bag survived |
| 32 | 2026-09-06 17:03 | `system-security` | still gone |

The key appears **nowhere in `Systemorph/Memex`** — not in a record, not in an overlay — so it was
never persisted at all. It was set by hand 2026-09-05, round-tripped away 1 h 42 min later, and
nothing anywhere went red: the shape this page exists to end, arriving one level further up than
last time.

Until it is committed the receiver has nothing to verify with, and the escalation above is what will
say so — it fires the first time that portal answers a verdict at all. So: set it in the **repo**
(never only on the node), on slot **`__1`**, because this instance's `__0` is `Store/Payments` and
demanding `X-Hub-Signature-256` from Stripe would 401 every payment delivery.

### The two shapes that were rejected, so they are not re-derived

1. **Read the record back.** The lane cannot: the inbox is anonymous to WRITE only, and reading a
   registration needs a mesh credential in CI plus a surface that does not exist.
2. **Wait for the consequence** — poll the satellites for the `repository_dispatch` the broadcast
   produces. Rejected on two counts: it is a timeout-bounded poll (the bound, not the fact, would
   decide the verdict), and it makes core's CD verdict depend on other repositories' state, which is
   the CI-to-CI coupling `main-cd.yml` has already deleted twice.

## A target declares the event kinds it accepts (#7863)

An organisation webhook subscribes to whole event KINDS, and it feeds every kind to every target it
posts to. The control instance's `Hosting/PlatformBuilds` received `check_run`, `check_suite`,
`workflow_job` and `workflow_run` deliveries at roughly nine times the rate of everything else. Each
one was written as a `WebhookEvent` node, which put it into the full-JSON, text-search and vector
indexes. The drain then dropped it unread, because those kinds are worth something only while fresh
and the inbox was hours behind. The write and the index churn were the whole cost, and nothing used
the result.

So a target may DECLARE which GitHub event kinds it takes in. The declaration rides on the allowlist
entry, next to `SecretConfigKey`, for the same reason: the record that makes a target reachable says
what it takes in, so the two cannot drift.

```yaml
WebhookInbox__Targets__0: "Hosting/PlatformBuilds"
WebhookInbox__Targets__0__SecretConfigKey: "Hosting:PlatformWebhookSecret"
WebhookInbox__Targets__0__AcceptedEvents: "pull_request,pull_request_review,pull_request_review_comment,issues"
```

The value is a comma-separated list. The list form (`…__AcceptedEvents__0`, `…__1`) works too.

| the delivery | the answer | stored |
|---|---|---|
| a declared kind (`X-GitHub-Event`, matched ignoring case) | 200 `accepted`, as before | yes |
| an undeclared kind | **200**, `"status":"ignored"`; counted on `meshweaver.webhook.deliveries.ignored` (tag `target`) | **never** |
| no `X-GitHub-Event` at all (the fleet's own signed envelopes, Stripe) | as before | yes |
| a target that declares nothing, or declares a blank value | as before; every kind | yes |

An ignored delivery is answered 2xx because the sender did nothing wrong. A refusal would only make
GitHub mark the hook as failing and retry. The filter runs **after** the signature check, so an
undeclared kind with a drifted secret is still a 401: the filter never hides a broken pair.

**Where the declaration lives, and why not on the target node.** The allowlist, the secret key and
the slot index are deployment-record configuration already, and `Deliver` reads them there for every
delivery. A declaration on the target node would put half of a target's intake contract in the record
and half in a node shipped by a module, which is the drift `SecretConfigKey` was placed on the entry
to prevent. The record also differs per instance where the node does not: the same `Hosting/PlatformBuilds`
node is fed by an organisation webhook on one instance and by nothing on another.

**What the declared set must be.** It is the set of kinds the target's consumer ACTS on, read from
the consumer's code, not the set its sender happens to post. A kind left out stops reaching the
consumer at all, so its fresh-event path is replaced by whatever backstop that consumer has. Name
each such path, and its backstop, in the change that narrows the set.

## 🚨 A stalled read answers 503, never a bare 500 (#6125)

Before storing, the endpoint confirms the allowlisted target exists with a `path:{target}` query.
When a query provider never delivers its Initial, the fan-in ends that read with
`QueryProviderStalledException` (policy `query-fanin-stall-terminal`). That exception used to
escape the handler, so ASP.NET answered a **bare 500** and logged it as an unhandled exception of
`WebhookInboxEndpoints.Deliver`. Production saw this on memex on 2026-10-04 and 2026-10-05, with the
query `path:Hosting/PlatformBuilds`.

The route now maps it the way the plugin-bundle routes do (#5345), through
`InstanceAuthResponses.UnavailableOnAStalledRead`. Only what
`AreaErrorClassifier.IsStorageUnavailable` classifies becomes **503 + `Retry-After`**, and the
body's `error` says nothing was stored. Every other fault still escapes, so a real defect stays
visible. Delivering again is safe: nothing was written on that path.

Pinned by `test/Memex.Portal.Shared.Test/WebhookInboxStalledReadTest.cs`. It has three cases: the
stall answers 503, an answered read answers 200, and an ordinary fault still escapes. Without the
mapping, the stall case fails with the production exception.

## 🚨 A store that refuses the create answers 503 too (#8878)

The mesh can refuse the inbox create itself with `NodeCreationRejectionReason.Unavailable`. It does this in two cases:

- **The write never started.** It was still queued in the store's write lane when the 30 s create deadline passed. It is then withdrawn, and nothing is written.
- **The insert started but reached no verdict in time.** The row may still land later.

Both refusals say that retrying is meaningful. They used to escape `Deliver` exactly like the stalled read above did: ASP.NET answered a **bare 500** and logged an unhandled exception of the endpoint, although only the store was busy. This happened on memex-cloud on 2026-12-14 at 14:45Z, and on 2026-12-15 at 14:20Z and 16:51Z.

The endpoint now reads the typed reason that `NodeCreationFailure.ToException` stamps on the exception, never its wording, and answers **503 + `Retry-After`**. Every other fault, including a refusal the mesh judged, still escapes.

The 503 body does **not** claim that nothing was stored, because a started insert may still land. That has one consequence for a sender that delivers again:

- A signed GitHub delivery is keyed by its delivery id, so it is never stored twice.
- An unsigned delivery can leave two records. The 500 this replaces invited the same retry.

Pinned by `src/Memex.Portal.Shared.Test/WebhookInboxCreateUnavailableTest.cs` in MeshWeaver.Plugins, the repository that holds the endpoint. It has four cases:

- a create refused `Unavailable` answers 503;
- an accepted create still answers 200;
- a judged refusal still escapes;
- the pure classifier gives the right answer.

The slowness behind the refusal is a separate defect; see #8876.

## The answer is the commit, not the create's reply (#6039)

One GitHub delivery was logged `Node created at Hosting/PlatformBuilds/_Inbox/…` about 200 ms after
GitHub sent it. GitHub still recorded no response within its 10 s limit. The endpoint used to answer
on the `CreateNodeResponse`, and that reply depends on two things the sender does not care about:

- **The post-creation handlers.** The reply is posted only after every matching
  `INodePostCreationHandler` has finished. None matches a `WebhookEvent` today, but nothing kept one
  from being added, and each would have held the HTTP answer.
- **The node-operation hub's own block.** A responder enqueues its outgoing reply on its own action
  block before routing it (request-fate trail: `RESPONSE_POSTED target=portal/reads-… ↩ reply#1:
  RECEIVED @portal/nodeops-… → ENQUEUED → QUEUED queue=main`). Anything that kept
  `portal/nodeops-{meshId}` busy at that moment held the answer for a row already committed. Issuing
  the create from another hub does not help, because the reply still leaves through that block.

**The fix answers on the commit.** `WebhookInbox` stores through
`IMeshService.CreateNodeAnsweredOnCommit` (`src/MeshWeaver.Mesh.Contract/Services/CreateAnsweredOnCommit.cs`).
It subscribes to `IMeshInvalidationFeed` before posting the create, and it answers on whichever comes
first:

| signal | when it fires | what the sender gets |
|---|---|---|
| a `Created` change for the node's path | right after the storage write emitted; `WriteAndPublishCreated` publishes only post-commit | 200, stored |
| the `CreateNodeResponse` | after the handlers, through the block | 200 on success, or the refusal |

A refusal before the commit still reaches the sender, because no commit was announced and the reply
carries the refusal. A failure after the commit cannot change an answer already given. The owning
hub logs a faulting post-creation handler where it runs (`RunPostCreationHandlersObs`). The handlers
still run, just no longer on the request.

Once the commit has answered, the endpoint stops waiting for the reply: the reply subscription is
disposed at once, and the create continues at its owner. No callback stays registered on the issuing
hub for a reply that may never be routed back, so a reply that never arrives costs nothing per
delivery. Both signals answer with the same value, the node's path. The feed carries the path and
not the stored node, so a caller that needs the stored node reads it from `GetMeshNodeStream(path)`.

🚨 **Only a node type whose create contract ends at the row may answer on commit.** A type with a
post-creation handler that declares `FailsCreateOnError`, such as a Space and its creator grant, can
still roll itself back after the commit. An answer given on commit would report a success the mesh
later retracts. A `WebhookEvent` is a verbatim record that consumers pick up from their own inbox
query, so no handler is part of its contract.

Pinned by `test/Memex.Portal.Shared.Test/WebhookInboxAnswersOnCommitTest.cs`. A post-creation handler
for `WebhookEvent` holds the reply after the commit until the test releases it, and the client uses
GitHub's 10 s timeout. With the endpoint answering on the reply again, the held case fails with
`HttpClient.Timeout of 10 seconds elapsing`, which is the incident. **Not established:** which turn
held the node-CRUD block at 18:10:31Z on 2026-09-26. That remains the open question of #2543, and
this change makes the inbox's answer independent of it.

## Where the code lives

- `memex/Memex.Portal.Shared/Api/WebhookInboxEndpoints.cs` — the anonymous `POST /api/hooks/{target}`
  endpoint: allowlist check → 404, `ContentLength > MaxBodyBytes` → 413, target-node existence,
  then the `WebhookEvent` write.
- `src/MeshWeaver.Graph/Configuration/WebhookEventNodeType.cs` — the `WebhookEvent` node type, the
  allowlist reader (`WebhookInbox.ReadTargets` → `WebhookTarget(Path, SecretConfigKey)` with its
  declared `AcceptedEvents`), the intake filter and its counter (`WebhookInboxMetrics`), the HMAC
  check (`VerifyHmacSha256`) and the constants both ends share: `TargetsConfigSection`,
  `SecretConfigKeyName`, `SignatureHeader` and `MaxBodyBytes = 1024 * 1024`.
- `src/MeshWeaver.Mesh.Contract/Services/CreateAnsweredOnCommit.cs` — the create that answers on
  the store's commit (#6039).
- `test/MeshWeaver.Graph.Test/WebhookInboxTest.cs` — the pair that pins the fix:
  `SignedTarget_WithTheRightSecret_IsAccepted` against
  `SignedTarget_WithADriftedSecret_IsRefused_AndStoresNothing`. Both returned `Accepted` before
  #3312; if a change ever makes them agree again, the hole is back.
  The declared intake filter is pinned there too: `UnacceptedGitHubEvent_IsAnswered2xx_Counted_AndNeverWritten`,
  `AcceptedGitHubEvent_IsWritten`, `TargetWithNoDeclaredSet_AcceptsEveryKind`,
  `DeliveryWithoutAGitHubEvent_IsWritten_OnADeclaringTarget` and
  `UnacceptedGitHubEvent_WithADriftedSecret_IsStillRefused`.
