---
Title: "First-run setup on a PROVISIONED instance"
Abstract: >
  A fleet-provisioned instance boots fully configured and with nobody able to sign in to it. The
  first-run wizard does not appear (it keys on "no storage"), the onboarding gate's first-user
  promotion does not fire (it keys on "no admin grant"), and the only remaining door is an
  undocumented endpoint whose secret nobody set. This page is the measurement of that gap on
  an SME client instance, and the design that closes it. A provisioned instance now starts at
  sign-in and its first human to onboard becomes platform admin (policy
  `first-sign-in-becomes-admin`, MeshWeaver.Plugins#2421). The grant that blocked it was measured on
  2026-09-27: the image's own `Auth:GlobalAdmins: ["rbuergi"]`, seeded statically on every instance
  (MeshWeaver.Plugins#2430, #2431).
Icon: <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="16" y="16" width="6" height="6" rx="1"/><rect x="2" y="16" width="6" height="6" rx="1"/><rect x="9" y="2" width="6" height="6" rx="1"/><path d="M5 16v-3a1 1 0 0 1 1-1h12a1 1 0 0 1 1 1v3"/><path d="M12 12V8"/></svg>
---

# First-run setup on a PROVISIONED instance

**The symptom, 2026-09-16.** An SME client instance (`fabrikam.example.com`) came up healthy, over its own certificate,
with `Features:Onboarding:InvitationOnly = true`. The maintainer signed in and was told the portal
is invitation-only. Correct, and useless: *"first user should become global admin, otherwise who is
going to attend"*. An instance nobody can administer is not provisioned, whatever the rollout says.

## Why no existing path caught it

Three mechanisms exist. Each is sound, and each keys on a condition a provisioned instance does not
meet.

| Mechanism | Fires when | Why the SME client instance missed it |
|---|---|---|
| The first-run **wizard** (`ISetupCatalogProvider`, `PortalSetupCatalogProvider`) — storage, sign-in, models | `MeshBuilder.IsAwaitingSetup`: no `Graph:Storage` configuration **and** no complete `instance.json` | A provisioned instance is configured by its ConfigMap, rendered from its `Hosting/Deployment` record. It has storage, so it is never awaiting setup. The wizard is for an empty image an operator installs on purpose |
| **First-user promotion** (`OnboardingGate.Decide`) — the first visitor is admitted and made platform admin | **Since MeshWeaver.Plugins#2430:** no HUMAN administrator (`AdministratorProbeService.HasHumanAdministrator`): no undenied `Admin` grant in `Admin/_Access` whose holder is a non-platform identity with an Active `User` node, read as System. *On 2026-09-16, when the SME client instance failed:* no `AccessAssignment` at all under `Admin/_Access` | That instance's refusal *is* the evidence that a grant already exists there: with none, `isFirstUser` is true and the visitor is admitted even on an invitation-only portal. **Whose grant it was is now measured (2026-09-27, see below):** the IMAGE's own seed, `Admin/_Access/rbuergi_Access`, for a person who had not yet onboarded |
| **`/bootstrap/first-admin`** (`BootstrapController`) — secret-gated, materialises the first admin | `Bootstrap:Secret` is configured | Provisioning never sets it. The endpoint answers `404` when unset — correct, and indistinguishable from "no such endpoint" |

So the gap is not a missing mechanism. It is that **"configured" and "administered" are different
states, and only the first one is modelled.** A provisioned instance is fully configured and has no
human in it.

## 🚨 A provisioned instance starts at SIGN-IN, and its first human becomes admin

**Policy `first-sign-in-becomes-admin`** (`Doc/Architecture/PolicyNotProse`) — it supersedes "The
rule" below for a provisioned instance. The maintainer, on
the control instance (provisioned healthy, and every visitor sent to a `/setup` whose link
nothing had minted): *"this must work after new deploy. must log in first user then take him as
admin"*, *"setup login from start"*. As built in MeshWeaver.Plugins#2421:

- **Entry.** An instance with no human administrator sends an **anonymous** visitor to **sign-in**
  (`SetupEntry.SignIn` → `/login`), not to `/setup`. A signed-in visitor carries on. `/setup/{link}`
  still works for a link that was actually minted; it is no longer where everybody is sent.
- **Promotion.** The first person to complete onboarding is made platform admin by
  `OnboardingGate`, the bootstrap rule every instance already had, which also bypasses
  invitation-only for exactly that person. The question it asks is **is there a HUMAN
  administrator?**, and there is ONE function that answers it:
  `AdministratorProbeService.HasHumanAdministrator` (MeshWeaver.Plugins
  `src/Memex.Portal.Gui/Setup/`, #2430). A human administrator is an undenied `Admin` grant in
  `Admin/_Access` whose holder is (a) not `System`, `Anonymous` or `Public` **and** (b) has an
  **Active mesh `User` node**. In other words, somebody has actually signed in and onboarded as that
  holder.
- **One rule, every gate.** The onboarding page load and the onboarding submit both reach the rule
  through `OnboardingAdmissions.Read`, which is also the one write chain (`OnboardingAdmissions.Complete`).
  The entry page asks the same function. Core's `OnboardingMiddleware` makes no admission decision,
  and `/bootstrap/first-admin` is secret-gated, so neither holds a copy.
- **It reads as System, both halves.** Each query is BUILT inside its own `RunAsSystem`.
  `workspace.GetQuery` binds identity and RLS when it is called, and the User-node query is issued
  inside `SelectMany`, after the grants' scope has closed. A visitor who may not read `Admin` sees no
  grants, and promoting on that answer would make every sign-up the first user (the
  43-root-superuser shape, #743). As a visitor, `nodeType:User` is pinned to the `Auth` mirror they
  cannot read and answers 0. **It fails closed:** a timeout, a fault, no snapshot or an untyped
  grant all answer "administered".

### Measured root cause (2026-09-27): the image seeded the administrator

The control instance was reset on 2026-09-27: its database was dropped, re-created and provisioned
fresh on `memex-control:3.0.0-ci.9445`, which already contained #2421. The entry page correctly sent
the maintainer to sign-in, and onboarding still answered "invitation-only, not invited". The grant it
counted was **not in the database at all**:

- The control image, like the portal image, is MeshWeaver.Plugins `src/Memex.Portal.Distributed`.
  Its shipped `appsettings.json` carried `"Auth": { "GlobalAdmins": [ "rbuergi" ] }` (since
  2026-08-25).
- `memex/Memex.Portal.Shared/MemexConfiguration.cs` → `AddMeshNodes(GlobalAdminSeed.Build(configuration))`.
  `GlobalAdminSeed` turns every configured id into a **static** `Admin/_Access/{id}_Access`, on every
  instance, at every start, empty database or not.
- #2421's `AnyNonPlatformGrant` counted any holder that is not a platform identity. `rbuergi` is
  not, so the first-person override was off. Invitation-only then refused the very person that grant
  names, because nobody had yet onboarded as `rbuergi`.

The same shape is visible, read-only, on the public instance, the company working instance and the enterprise client's instance:
`Admin/_Access/rbuergi_Access` with no version and no lastModified, which is the static node's
signature. The SME client instance's 2026-09-16 refusal is the same mechanism.

Proof by test, not by assertion: `FirstPersonBecomesAdminOnAFreshInstanceTest` (MeshWeaver.Plugins
`src/Memex.Portal.Gui.Test`) boots a mesh with row-level security on an empty store. It seeds
exactly what the image's shipped `appsettings.json` seeds, plus a record-seeded holder and a
`system-security` grant, and drives the gate the page runs.
- Six of its seven cases fail under #2421's rule. The first failure is "the first person … must be
  admitted".
- All seven pass under the human-administrator rule.

The seed itself goes in MeshWeaver.Plugins#2431, a draft. The image then seeds no administrator; an
instance that wants a configured one declares `Auth__GlobalAdmins__N` on its own record and overlay.
That PR is a draft because on some instances the static seed may be the maintainer's only
platform-admin grant.

**What the rule does NOT change.** A grant seeded for a person counts **from the moment that person
has onboarded**. Existing non-admin users never switch the bootstrap off. Two people completing
onboarding in the same instant can both read "no human administrator"; that race predates this
rule and is not closed by it.

**The condition this rests on. It is the reason the older rule below said "arriving first is not a
credential".** "First" now means *the first person the instance's sign-in admits*. On the
**enterprise target** (the client's own estate — see "Where an estate's instances are declared" in [Instances](../Instances))
sign-in is the client's **single-tenant** Entra application, so the first person through the door
is someone in that organisation's directory. On an instance whose sign-in admits the public
(Google, LinkedIn, a multi-tenant Microsoft app), the same rule would hand the instance to whoever
arrives first. Such an instance must not be provisioned without an administrator: a setup link or a
record-declared first admin. The deployment record is where that condition is decided.

### Who may claim the first administrator differs per instance

Maintainer, 2026-11-12: *"it should be different for every instance"*. Who owns an instance decides
who may become its first administrator, so the claim is **declared per instance**. It is never a
fleet-wide default, and never an identity baked into an image or an installer.

**One Mac hosts several instances with different owners.** A typical fleet Mac Studio runs an
instance for **control** (Systemorph's), **a customer instance** (the client's) and **build servers**
(Systemorph's). The Mac itself is enrolled in **Systemorph's Intune** tenant, but that says nothing
about who owns each instance on it. So ownership is read per instance, never per machine:

| Instance (several may share one Mac) | Whose property | Who may claim the first administrator |
|---|---|---|
| **Systemorph's own instances**: the Mac's control or local instance, its build servers | Systemorph's. The `com.memex.local` profile Intune delivers carries the owner's answers | the declared owner, `Instance__Owner__Email`, which here is **typically a Systemorph employee** |
| **A customer instance**, wherever it runs (a fleet Mac included) | **the client's property** | the client's own person, declared on that instance's record. **Systemorph employees generally do not have access**: no account, no grant, and never the first administrator. The Mac's owner from the Intune profile is **not** this instance's owner |

What follows from that:

- **No installer seeds an administrator.** `memex-local` writing `Auth__GlobalAdmins__0` from the
  owner is the static-seed shape measured above. The grant exists before anyone has signed in, so
  the first-person rule is off. The owner is declared as `Instance__Owner__Email` only, and that
  person becomes administrator by **registering**. The rule: someone who signs in and does not
  complete onboarding must leave no `User` node behind. Onboarding writes the `User` on completion
  (`OnboardingAdmissions.Complete`); that no other sign-in path writes one first is not yet pinned
  by a test, and is part of the work below.
- **The declared owner is the only identity whose first registration claims administrator**, so an
  instance with a public name is not handed to whoever reaches its sign-in first. Anyone else is told
  the instance is not set up yet, and no user is created for them. (To be built: the
  owner-email check in `OnboardingAdmissions` and the `memex-local` change. Until both land, a
  fleet Mac still carries the static seed.)
- **On a customer instance, Systemorph operates the deployment, not the content.** Rolls, recycles
  and configuration go through CD and the control lane. A Systemorph employee does not sign in to
  administer it, and the instance's record must never name one as its owner or first administrator.

## The rule (2026-09-16 — superseded for provisioned instances, see above)

> An instance that has **no human administrator** serves a SETUP surface at its entry point, not a
> welcome page — and completing that surface requires a secret the operator holds, never merely
> arriving first.

Two halves, and the second is why the first is safe.

### Who may complete it

**A one-time setup token, minted during provisioning into the instance's own Key Vault prefix**, and
mapped into the instance like every other secret it holds.

The alternative — an allow-list of emails on the deployment record — was weighed and rejected as the
*primary* gate. It authenticates a claim the instance cannot yet verify: sign-in may itself be one
of the things setup is there to configure, and on an instance whose only provider is misconfigured
the allow-list locks the door it is meant to open. The token is a bearer secret held by whoever
provisioned the instance, which is exactly the person entitled to finish it. The record's allow-list
remains useful as a *second* condition where sign-in already works, and the design keeps room for it.

**Refusal is legible and closed.** No token, a wrong token, a token already spent, an unreadable
expected value — each refuses, and each says which, because "it says invitation only" is precisely
the message that cost a morning.

**Single use.** The token is consumed when setup completes. An endpoint that stays open until a
human remembers to remove its secret is the shape `/bootstrap/first-admin` has today, and it is the
one thing about that endpoint this design does not copy.

### What it collects, and where the answers go

Driven by what **this instance's own configuration** still lacks, not by a hard-coded form: the
sign-in routes the image can serve and whose client id or secret is unset, the model providers with
no key, mail, and anything else whose absence the health checks already report.

🚨 **The portal does not write to Key Vault, and this design does not ask for that right.** Measured
in the estate's own infrastructure code: the portal identity holds *Key Vault Secrets User* (read),
the hosting operator holds *Key Vault Secrets Officer* (write). That split is deliberate — a portal
that can write secrets is a portal whose compromise writes secrets — and it matches the fleet rule
that everything is steered from the control instance.

So the answers travel:

1. the setup surface holds a secret **in memory only** — never a node, never a log line, never a URL;
2. it hands the answers to the **control instance** over the existing signed channel;
3. the control instance writes them as vault objects under the instance's own
   `keyVaultSecretPrefix`, through the operator path that already writes `{prefix}…` objects, and
   records the non-secret half on the instance's `Hosting/Deployment` record;
4. the instance reads them at its next start, because sign-in schemes are registered while the host
   is being built and nothing re-registers them afterwards. The surface says so rather than implying
   a live effect it cannot deliver.

The naming rule is the fleet's existing one, `{keyVaultSecretPrefix}{Section}-{Key}`, so a value
collected here lands where a value provisioned by the operator would have landed. Nothing learns a
second convention.

### What does not change

Invitation-only stays on. Setup ends with exactly one platform administrator, who invites everybody
else through the path that already exists. Setup is not a second way to onboard users; it is the way
the first administrator comes to exist.

## Who runs it, and who ends up administering

Maintainer, 2026-09-16: *"and we hand it out and admin the subs"*.

| | SME tier | Enterprise tier |
|---|---|---|
| Who runs the wizard | **Systemorph.** We choose the sign-in provider, enter the model keys, select the plugins | the client's own people — the estate, the directory and the subscription are theirs |
| What the client receives | a portal that already works, and **nothing in Azure**: no subscription role, no cluster, no vault | their own estate, which they may administer |
| Who administers the instance | **the client's person, named during setup** | whoever they name, usually themselves |
| The setup link | never leaves Systemorph: minted at Provision, read out of the vault by the control instance, used minutes later from the maintainer's machine ⇒ default lifetime **4 hours** | has to reach another organisation ⇒ longer, still bounded (3 days) |

So **the wizard must be able to name an administrator who is not the person completing it.** A flow
that can only crown the current session is wrong for the tier we actually operate. The named person
is granted platform admin through the existing onboarding write path, and — when they are not the
one at the keyboard — invited through the **platform's invitation path**, never a hand-written mail:
the instance stays invitation-only afterwards, so a Pending invitation is what admits them.

**Hand-out is an explicit end state, not an implied one.** Setup ends with: an administrator, the
instance's configuration, its plugins installed, and a report of *what the client will see at first
sign-in* — which provider's button, which plugins, and anything still unconfigured. A hand-over
nobody can describe is a hand-over that comes back as a support question.

## What is hard-coded today, and where each key should live

Maintainer: *"essentially everything you have now hard-coded in the config, e.g. that msft login is
being used. ⇒ unhardcode and get through wizard."* Measured on the SME client's record (`mesh/Deployments/fabrikam.json`) and its
overlay, 2026-09-16:

| Key, as it appears today | Today | Should be |
|---|---|---|
| `signIn.provider` = `Custom`, `signIn.microsoftClientId` | record | **wizard**, record for an instance we pre-configure. Which provider a client signs in with is theirs, not a line in our file |
| `Authentication__Microsoft__ClientSecret` → `fabrikam-Authentication-Microsoft-ClientSecret` | vault object, named on the record | **wizard → vault.** The name stays derived, so a collected value lands where a provisioned one would |
| `email.enabled` = `false` | record | **wizard.** Without mail an invitation-only instance cannot admit anybody |
| model/LLM providers and keys (`fabrikam-OpenRouter-ApiKey`, never created) | nothing — the record deliberately states none | **wizard → vault** |
| `pluginRepos[]` (one mount, `Plugins` → the plugin registry instance) | record | **both.** The wizard offers the catalog and can ADD a mount; the record keeps what a pre-configured instance ships with |
| `preInstall` = `["Essentials"]` | record | **both**, with the manifest's `preInstalled` flag shown for what it is (below) |
| `ConnectionStrings__memex` → `fabrikam-db-connection` | vault object, operator-written | **record + platform.** On SME the database is ours: provided, never asked |
| `Ai__KeyProtection__MasterKey` | vault object, operator-written, never regenerated | **platform.** It seals the instance's stored values; a wizard must not offer to change it |
| `PluginCatalog__RegistryToken` | vault object, operator-written when the deployment consumes a plugin registry or image pull Secret | **platform** |
| `Features__Onboarding__InvitationOnly`, `Hosting__Deployment`, `Hosting__ReportTo`, `PreWarm__*` | record | **record.** Fleet decisions about how the instance is operated, not about the client |

The rule behind the table: **what the client's world answers goes in the wizard; what the fleet
decides about operating the instance stays on the record; what the estate supplies is platform.** An
instance that states none of the wizard half must be fully configurable through the wizard rather
than refusing to start; an instance we pre-configure keeps stating them.

The registry token is **not a prerequisite for every deployment**. Provision requires it when the
record maps `PluginCatalog__RegistryToken` (or its per-registry token key), when Provision registers
the instance at a consumer registry, or when an `imagePullSecret` will be written from it. The plan
passes the mapped vault and object to the operator, so the check is for the same object the pod
mounts. A record with no such mapping, no registry consumer and no pull Secret explicitly skips the
check; direct legacy calls to `hosting-kv-ensure` still require the conventional object unless they
opt out. This is why a catalog-less control record can provision without a key the portal does not
mount.

## Which requirements are asked, by tier

Maintainer, correcting an earlier draft: *"let's leave db fixed for sme tier."*

| Requirement | SME | Enterprise |
|---|---|---|
| database, storage and file shares, registry, observability, certificates | **platform-provided.** Shown as provided: not a field, not a "create it for me" offer, not a blank that can be got wrong | the client's estate supplies them, so the wizard asks and guides |
| the sign-in provider, its client id and secret | asked | asked |
| model/LLM keys | asked | asked |
| mail | asked | asked |

The tier is read from the deployment record, and it drives both *which* requirements are asked and
*who is expected to answer them*. Asking everything everywhere is how a person ends up typing a
connection string for a database they do not own.

## Where each secret comes from

**Every secret lives in the client's own Key Vault. What differs is who puts it there** — and the
wizard shows which, because a field whose source is invisible is a field somebody will type into.

| Source | Who writes the value | In the wizard |
|---|---|---|
| **GitHub** | the client's config repository declares the mapping (`keyVaultSecrets`: config key → vault object, with the vault named in `deployments/aks/envs.json`) and its own pipeline creates the value | **pre-populated and READ-ONLY**, labelled *GitHub* — changing it means changing the repository |
| **Registry** | issued when the instance registers at the plugin registry | read-only: a typed value boots an instance nothing trusts |
| **Setup** | the client provides it | the field they fill, written to their vault through the control instance |

Measured on the enterprise client's live instance, 2026-09-18 — vault `<vault>`, prefix
`memex-`:

- **From the repository**, created by the estate's pipeline: `memex-db-connection`,
  `memex-orleans-connection`, `memex-postgres-password`, `memex-Ai-KeyProtection-MasterKey`,
  `memex-Bootstrap-Secret`, `memex-Hosting-PlatformWebhookSecret`, `memex-AzureFoundry-ApiKey`,
  `memex-Anthropic-ApiKey`.
- **From registration**: `memex-PluginCatalog-RegistryToken`.
- **Asked**: the Entra sign-in app — client id, tenant id and `memex-Authentication-Microsoft-ClientSecret`
  — the mail credentials, and any model key the client brings rather than the estate's Foundry.

This is the enterprise shape. On the SME tier the estate is ours, so the same list is platform-provided
and shorter to ask about; the tier still drives what is a question at all.

### Two things the wizard must not repeat

🚨 **A config key declared TWICE is an outage.** The enterprise client's values carried
`Authentication__Microsoft__ClientSecret: ""` beside the vault mapping for the same key. The empty
one won: the sign-in handler threw on every request and the portal went down (2026-09-18). So a value
whose source is GitHub shows the ONE source that wins, and the platform must not render a second
empty placeholder for a key the vault already supplies. The wizard reports both variants — an empty
placeholder and a literal second value — and never echoes the value into the problem text.

🚨 **The vault OBJECT name is shown beside every field.** It is derived from the instance's prefix,
and a mapping that names an object the vault does not hold fails the **whole CSI mount**: every new
pod stays pending with no IP and no log line, not merely that one key. A name nobody can see is a
name nobody can check.

## The two live instances, and what the dialog builds for each

Measured 2026-09-18. Both must be expressible in ONE dialog; the tier is what decides which pages
exist at all.

| | **Enterprise client** (`globex`) | **SME client** (`fabrikam`) |
|---|---|---|
| Estate | its own: tenant `<tenant-id>`, subscription, cluster, vault `<vault>` (prefix `memex-`), registry, GitHub App | none — hosted on our shared cluster, our shared vault, prefix `fabrikam-` |
| Configuration lives in | `<client-deployments-repo>` → `deployments/aks/<env>/values.<release>.yaml` | the mesh record `Deployments/fabrikam` |
| So "already provided" means | *declared in the client's repository* | *set on the deployment record* — 🚨 an SME client has no repository to be pointed at |
| Provided (greyed, with vault object) | the two connections, `Ai__KeyProtection__MasterKey`, `Bootstrap__Secret`, `Hosting__PlatformWebhookSecret`, `PluginCatalog__RegistryToken`, `AzureFoundry__ApiKey`, `Anthropic__ApiKey`, `Authentication__Microsoft__ClientSecret`; sign-in client id, tenant, host, registries | `ConnectionStrings__memex`, `Ai__KeyProtection__MasterKey`, `Authentication__Microsoft__ClientSecret`, `PluginCatalog__RegistryToken`; sign-in client id; the `Plugins` mount |
| Asked | the mail app (no `email` block exists there today, so invitations are undeliverable), any model key they bring | the OpenRouter key → `fabrikam-OpenRouter-ApiKey`, and mail |
| Platform-provided, **no page at all** | — (its estate is its own) | database, storage, registry, certificates, DNS |

**One vault object behind several keys is ONE field.** The enterprise client's registry token answers
`PluginCatalog__RegistryToken` and two indexed `Registries__N__Token` keys; its Foundry key also
answers `Embedding__ApiKey`. Rendering one field per key invites three different answers, which is
the double-declaration hazard wearing another hat.

**Three states, and the third is not a disabled box.** Provided (pre-populated, disabled, labelled
with source and vault object), Asked (collected, written to that client's vault), or
platform-provided — settled, with **no input rendered**. A greyed database field on the SME tier
still invites *"why can I see this"*; the rule is that the database is fixed there.

### Completion is what closes the window

🚨 An instance nobody can administer has to be OPEN for the first person to get in. The enterprise client's instance runs
with `Features__Onboarding__InvitationOnly: "false"` today — a hole held open by hand. So the flow is:
the setup link → the first authenticated user becomes global administrator → **completion switches
onboarding back to invitation-only**. Not a note for somebody to remember: a window closed by the
flow cannot be forgotten. It is closed *after* the invitation, because closing it first would refuse
the very invitation that carries the instance to its new administrator.

### The invite page may not appear to send

The SME client instance's `email.enabled` is `false` deliberately — its overlay had borrowed the public instance's mail
app, and a customer portal must not send through that. Until the instance has a mail registration of
its own, an invitation is **recorded and not delivered**, and the page says so rather than reporting
a send that did not happen.

### The objects that do not exist

*"It should also show me secrets which don't actually exist"* — policy `setup-secrets-three-valued`
([Policy Not Prose](../PolicyNotProse) carries when and by whom). Provenance and the object name are
not enough; the third state is a mapping the record or repository **declares whose object is not in
the vault**. The ramp-up gates cannot know this — they deliberately carry no
credential, so they assert that a mapping is *declared*, never that its object *exists*. The dialog
runs on the instance, which mounts that vault with *Key Vault Secrets User*: a read right, which is
exactly what an existence check needs. It asks the object's **versions listing**, so existence is
answered without a value ever entering the process.

The answer is three-valued on purpose. `200` is *exists*, `404` is *missing*, and everything else —
a 403, a timeout, no route — is *not checked*, never either answer: "missing" on a permission error
sends somebody to create an object that exists, and "exists" hides the very row the probe is for.
Missing rows sort first and say what a deploy would otherwise say: a declared-but-absent object fails
the whole CSI mount, every new pod pending, so it is created **before** the deploy.

The measured case: the enterprise client's record mapped `GitHub__App__PrivateKey → memex-GitHub-App-PrivateKey`
until 2026-09-20, an object that never existed in its vault, and nothing surfaced it
until a deploy tripped over it.

### The first administrator learns nothing here

*"The learning path I don't need for first onboarding of global admin"* — policy
`first-admin-no-learning-path` ([Policy Not Prose](../PolicyNotProse)). An ordinary new user is
**seeded** with four documentation sections in `User.PinnedPaths`; the first global administrator is
seeded with none. They are setting the instance up, not learning it. The flag that says which is
`UserOnboardingRequest.IsPlatformBootstrap`, set by the code that KNOWS it is materialising the first
administrator — `BootstrapController.FirstAdmin` today — never by the person filling in a form.

**A seed, not a value every onboarding re-imposes.** The recovery endpoint is documented as
re-runnable ("already exists" is a successful step, because a re-run still wants the Admin grants),
and the onboarding page re-submits after a lagged existence check. Both reach `CreateUser` for a user
who already exists, and that write lands the profile through the full-instance upsert, whose update
leg takes `Content` wholesale — so until this rule was pinned, a re-run replaced the pins with the
seed: the four sections for an ordinary user, `[]` for the first administrator, silently erasing
whatever they had pinned since (found in review, #5077). `CreateUser` therefore declares
`PinnedPaths` as a **create-once member** on the upsert (`FoldRule.KeepExisting`, the shape #4928
added for exactly this): the seed lands when the profile is created, and on an existing profile the
owner keeps the pins it holds, whatever the request carries. Every other profile member still lands
wholesale — a re-submitted form carries what the person just typed, and repairing a display name is
what the existing-user leg is for. `OnboardingPinsAreSeededOnceTest` holds both sides: a first call
seeds, and a second call after the user has pinned something leaves that pin exactly where it was.

## The plugin catalog in the wizard

The wizard shows the catalog of the registry the instance is mounted on, lets the person select what
to install, and lets them add further registry mounts — the record's `pluginRepos` concept extended,
not a second one invented.

**`preInstalled: true` is respected and shown, never silently overridden.** A package whose manifest
carries it installs itself whatever anyone ticks. That flag is how the SME client instance came up with
`GoogleMaps/Gallery` and `MyAi/Panel` — content whose store-delivered module never arrived — and
therefore with two NodeTypes it could not compile, a readiness gate that refused, and a 503 at the
edge. So such a package appears as **always installed** rather than as an unticked box that installs
anyway, and the surface says out loud when a package needs a store-delivered module no image ships.
MeshWeaver.Plugins#1959 turns the flag off for `Hosting`, which is fleet operations and has no
business on every instance; as manifests stop claiming it, entries become real choices with no
change to the selection logic.

### Plugins declare what they need

A plugin can need configuration before it works — *"plugins may require additional config, e.g.
database requires setup. we can give help there on how to get it set up, in azure"*. The declaration
belongs in the same `index.json` that already carries `preInstalled`, `tier`, `module` and
`requires`: each configuration key, whether it is a **secret** (vault) or plain (record), what stops
working without it, and — where the requirement means *"there must be a resource"* — how to obtain
it: the `az` command or portal path, what to copy back, and what it costs, kept next to the field it
fills.

- **Adoption is additive.** A manifest gains a `configuration` block and the wizard starts asking.
- **A plugin that declares nothing** behaves exactly as today: installed, nothing asked.
- **Selection and satisfaction are separate states.** A selected plugin whose configuration is
  incomplete is visible as such — installed-but-unconfigured — in the **health surface's own
  vocabulary** (`required_modules`, the bake gate), not a second one. This is the one rule that
  keeps the wizard from rebuilding that instance's shape: a requirement nothing could satisfy, reported
  Degraded from first boot, with a 503 at the edge and no explanation.
- **"Create it for me", where we legitimately can.** On the SME tier the instance runs inside
  Systemorph's estate, so the control instance can provision such a resource through the existing
  operator path instead of making a person do it by hand. It is an OPTION on the requirement, never
  the only path, and it is **unavailable on enterprise tier**, whose estate is the client's own
  subscription.

## The hand-off endpoint, and why it is not the inbox

The values the wizard collects reach the instance's vault through **one endpoint on the control
instance, at its own path** — `POST /api/hosting/setup-handoff` — and not through the control inbox.

**The inbox persists every event it receives.** That is what makes it an inbox: a lost callback can
be re-read. A body carrying a client's sign-in secret and model keys must not be persisted anywhere,
so bending the inbox to make an exception for one event type would leave that exception one refactor
away from being forgotten. The endpoint therefore keeps the inbox's **signature scheme** and none of
its **storage**.

**What is durable when it returns:** the vault objects, and nothing else. No node, no activity log,
no inbox row, no request log, no echo in the response. The values live in the process's memory for
the length of the call, and both the sending and receiving secret types override `ToString` so an
interpolated log line cannot leak one.

**Three checks, not one.** A signature proves the sender holds the shared secret; it says nothing
about *when*, so a captured request would stay valid forever. So the door also requires a
**timestamp** inside a five-minute window — judged in both directions, since a future timestamp
would otherwise extend a captured request's life — and a **nonce** that is refused the second time.
The replay check runs **last**, after the signature, so nobody who cannot sign can burn the nonces of
requests they do not own. The nonce cache is per-process: a replay can land on another replica
inside the window, which the short window and the fact that a hand-off is only accepted while the
instance still has no administrator both bound. A durable nonce store would close it completely, and
a nonce may be persisted because it is not a secret.

**Refusals**, each distinguishable: an unconfigured endpoint answers **404** — indistinguishable from
"no such route", so a control instance that does not offer this never advertises it; an unknown
instance answers 404 with a reason; a replay answers 409; a stale request 400; anything unsigned or
wrongly signed 401. A secret whose vault object name could not be derived is **refused rather than
written under a guessed name**, because a secret the instance will never read is a secret nobody can
find and an instance that still does not work.

🚨 **The prerequisite is a write grant — and the obvious way to give it is wrong.** The control
instance writes with the identity its pod runs as, and that identity is *not* the control
instance's. Measured 2026-09-16 on the shared portal identity (`<portal-identity>`, subscription `<subscription-id>`,
resource group `<aks-resource-group>`): one managed identity carries **five** federated credentials —
`system:serviceaccount:{<ns-1>,…,<ns-5>}:memex-portal-sa` — the control, public and build instances and two client instances. It is every portal's
identity on that cluster. Granting it *Secrets Officer* on the shared vault would give **write
over every object in that vault to every instance on the cluster, a client instance included** —
the exact opposite of why the hand-off goes through the control instance at all.

Two ways out:

1. **A dedicated identity for the control instance** — federated only to
   `system:serviceaccount:<control-namespace>:memex-portal-sa`, holding *Secrets Officer*, with the shared identity
   keeping read. The smaller change, and the recommended one.
2. **Or scope the grant per secret OBJECT** rather than per vault. Key Vault RBAC supports it, but it
   does not scale past a handful of names and still lands on the shared identity.

Until one of those exists, every value refuses with the vault's own 403 — reported as an actionable
refusal rather than a mysterious failure. The alternatives are worse still: handing the values to the
operator lane would put them in workflow inputs, and letting the instance write its own would give
every client portal write access to its secrets.

**The plain half is reported, not applied.** The record values, the selected plugins and the
administrator grant are writes to a deployment record and to another instance's mesh, which belong
to the operator path the fleet already steers from. The endpoint returns them as pending rather than
performing them quietly somewhere nobody audits.

## Considered and deferred: the instance asks for its own database

Maintainer, 2026-09-16: *"ok. leave it as is for now."* The database stays **platform-provided at
both tiers** — provisioned by the Provision plan, named on the record, connected through the vault
object the operator writes — and the wizard never asks about it. The alternative was weighed and
parked; the reasons are recorded here so the next person does not re-derive them.

The alternative was: ship an instance with no database and let the wizard ask for one — "create a
Postgres and paste the connection string". Three things stop it:

1. **The instance cannot serve that page.** Its pod waits for a database before it starts: the
   chart's `wait-for-postgres` init container gates the portal, and the migration job runs before it
   too. A wizard that asks for the database is a wizard the database has to exist for — the page
   would have to be served by something else, which is a second surface, not this one.
2. **The answer is not one string.** The database must be in the right region, carry pgvector, and
   be reachable from the cluster's network — on a private cluster that means a private endpoint and
   a DNS zone link, not a host name. Asking for a connection string invites answers that are
   syntactically fine and unreachable, and the failure lands at the next pod start, after the
   wizard is gone.
3. **It would move only half of anything.** An instance's attachments, file shares and logs stay in
   our estate on the SME tier by design. A client-owned database beside Systemorph-owned attachments
   is not "their data in their subscription"; it is the same commingling with an extra moving part.

When it *is* revisited, the honest form is the enterprise tier's, where the estate is already the
client's: the resource exists in their subscription, the guidance and the values are theirs, and the
wizard's job is to collect and validate rather than to conjure a database an instance needs in order
to run at all.

## The vault, and what a prefix is not

Each client instance gets **its own Key Vault**, the one its record already names — not a shared
vault with per-instance prefixes. Measured 2026-09-16: one managed identity is federated into every
namespace of the shared cluster (five at the time: the control, public and build instances and two client instances), so a prefix is a **naming
convention, not a boundary** — every instance's pod can read every other instance's objects.

🚨 **A per-client vault isolates nothing on its own.** The prerequisite is the identity half: an
instance needs **its own identity, federated only to its own namespace**, before a separate vault is
a separate trust domain. Until that lands, a per-instance vault is better bookkeeping and the same
blast radius — worth saying plainly rather than implying a boundary that is not there.

**This is the same decision as the write grant above, seen from the other side.** The maintainer
asked on 2026-09-16 whether client values should go to a dedicated vault per client or to one vault
with per-instance prefixes, and the answer was per-client vaults *because of* that shared identity: a
prefix is a naming convention, a vault plus its own identity is a boundary. The hand-off already
writes to **the vault the record names**, which is that shape — so nothing in this design has to
change when each client gets its own vault, and the dedicated control-instance identity is the same
piece of work read from the writing end.

## Sequence

```
provision  ──mints──▶  {prefix}Setup-BootstrapToken           (operator → vault, never printed)
instance   ──boots──▶  no human admin ⇒ entry point is SETUP, not WELCOME
operator   ──opens──▶  /setup, presents the token             (header or form field, never a query string)
setup      ──asks──▶   what this instance still lacks         (derived from its own configuration)
setup      ──hands──▶  control instance                       (signed channel; secrets in memory only)
control    ──writes──▶ vault objects + record keys            (operator identity, the only writer)
setup      ──grants──▶ ONE platform administrator             (the existing onboarding write path)
token      ──spent──▶  refused thereafter
```

## What this replaces, and what it keeps

`/bootstrap/first-admin` stays as the headless escape hatch for scripted scaffolds and the e2e
stack. It is hardened here rather than removed: the secret may be presented as a **header** instead
of a query parameter (a query string is logged by every proxy between the caller and the pod, and
this fleet ships those logs to Loki), and the comparison is constant-time. The query form still
works, and warns.

## Open, and deliberately not decided here

- **Whose grant the SME client instance already holds.** The refusal proves one exists; its origin is unestablished.
  The design is deliberately independent of that probe, so the answer changes nothing here.
- **The transport for the hand-off.** The control inbox is a signed channel that already exists, but
  it persists events; a secret must not land in one. Either a non-persisting endpoint on the control
  instance or an operator-run action is required, and that choice belongs with the person who owns
  the inbox.
