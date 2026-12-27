---
Name: Instance Telemetry
Category: Architecture
Description: Every registered instance leaves a record at its registry of which platform it runs and when it was last online, and reports its error signatures there so they reach the fleet's bug-triage dispatch — what is collected, by whom, how often, where it lands, who reads it, what is deliberately not collected, and the trust model
Icon: Pulse
---

# Instance Telemetry — who runs what, when they were last online, and what fails

**Every instance registered at a plugin registry leaves two things behind there, without anyone
operating it: a heartbeat with its platform version, and a digest of the errors it logs.** The
registry (for the fleet, the public instance) stamps the heartbeat onto the instance's own record and
turns each error signature into a triage submission, which the existing feedback relay carries to the
control instance's bug-triage intake — the same "dispatch" every person's feedback already reaches.

The question this answers is the one [Deployment Inventory](../DeploymentInventory) cannot: that
report is sent only by an instance with a `Hosting:Deployment` id — the installations the operator
runs — so a client's own installation, a developer's local mesh or a build host that merely *pulls*
from the registry was invisible. Every one of those authenticates against the registry to pull, and
that authentication is the one channel they all share. Telemetry rides it.

## What is collected

| Reading | Carried by | Lands as |
|---|---|---|
| **Last online** | every authenticated call that exchanges the instance key for a token (`POST /api/instances/token`), and every consumer inventory report (`POST /api/instances/inventory`) | `MeshWeaverInstance.LastSeenAt` on the instance record at `{owner}/MeshWeaverInstance/{instanceId}` |
| **Platform version + commit** | the `telemetry` field of the token request — `PlatformBuildInfo.PlatformVersion` and `.CommitHash`, the same identity `/api/version` answers | `LastSeenVersion`, `LastSeenCommit` |
| **Home URL** | the same field — `PluginCatalog:HomeUrl`, what the running instance says about itself (the registrant typed `HomeUrl` once at registration; this one refreshes) | `LastSeenHomeUrl` |
| **Package summary** | the same field — the package COUNT and an eight-digit digest over the sorted `id@version` set (`87 packages · 3f9a1c2e`), never the list | `LastSeenSummary` |
| **Error signatures** | `POST /api/instances/errors`, a bounded digest of NEW or ESCALATED signatures since the last accepted digest | one `Feedback/Feedback` submission per (instance, signature) at `Feedback/_Submissions/fb-err-…` on the registry, relayed to the control instance's `Hosting/Triage/feedback/…` |
| **A process that died** | the same digest, sent by the NEXT process of that host ([below](#a-process-that-died-is-reported-by-the-next-one)) | the same submission, with a count |
| **Plan** | nothing new — it is the licence already on the record | shown beside the readings |

The full module list of an instance that reports one stays where it is:
`{Ops}/ConsumerReports/{instanceId}` on the registry and `{Ops}/Modules/{deployment}` on the control
instance ([Deployment Inventory](../DeploymentInventory)). Telemetry is deliberately the SMALL reading
every instance leaves, not a second inventory.

## What is deliberately NOT collected

- **No content.** No node, no path of a node, no file, no message body, no search term.
- **No people beyond the registration.** The record already names the registering user (owner id,
  name, e-mail — given at registration, by the owner). Telemetry adds nobody: an error digest carries
  no user id, and every text field is run through `TelemetryRedaction.Mask`, which removes e-mail
  addresses, bearer/basic credentials, JWTs, known token prefixes, query-string and `key=value`
  secrets and URL user info — on the sender before it leaves, and again on the registry.
- **No log lines.** A signature is a logger category, an event id, the message TEMPLATE (the
  `{OriginalFormat}` of the structured log call — placeholders, no values; the exceptions below), the exception TYPE and the
  first application FRAME (`Type.Method`, no arguments, no file, no line), with a count and first/last
  seen. There is no field for a formatted message, a stack trace or a sample, so a digest cannot leak
  what a line might carry. A record logged WITHOUT a template (`LogError($"…")`, a pre-formatted
  string) ships no text at all — its template reads `(pre-formatted message: text withheld)`,
  because its words are values and a bare word may be a person's name that no pattern can tell from
  a template word. Its value-free shape (`TelemetryRedaction.Normalize`: GUIDs, hex runs, quoted
  literals, paths and numbers become placeholders) is hashed into the signature so two such sites
  stay two signatures, and goes nowhere else.
- **The exception CODE, when there is one.** A database exception's SQLSTATE
  (`DbException.SqlState`, found on the exception or anywhere on its inner/aggregate chain) ships as
  `exceptionCode` — five characters of `0-9`/`A-Z`, a class of failure and never data; anything else
  is dropped on both the sender and the bound. It joins the signature hash only when present, so a
  `57P01` restart and a `42883` query defect at one site are two findings, and every signature
  without a code keeps the key it always had (MeshWeaver#9678). Optional on the wire: a receiver that
  predates it ignores the member. The registry's filer (`InstanceErrorDigestFiler`, MeshWeaver.Plugins#8013)
  filters it again and files it on the submission: in the message's Exception line as
  ``(SQLSTATE `53200`)`` and in its context as `exceptionCode=53200`. A submission without a code reads
  as before.
- **A router-traffic report names its message type and role, and nothing else of itself.** In the two
  `ROUTER_TRAFFIC` templates ([Router Traffic Detection](/Doc/Architecture/RouterTrafficDetection)) the
  `{MessageType}` and `{Role}` placeholders are replaced by those two NAMES, for example
  `ROUTER_TRAFFIC ORIGIN: SubscribeRequest was POSTED with the mesh hub as sender (sender: {Sender}, …`,
  so two call sites that post different types are two signatures (MeshWeaver#10150). The names do not come
  from the logged values: a NACK's `{MessageType}` value holds two addresses and a failure reason. The
  detector states them in the record's event name (`RouterTrafficReport`), built from CLR types, and the
  sender accepts only a known role and plain type identifiers. A NACK reads
  `DeliveryFailure/<failed type>`; the failed type of a packaged message is named only when the hub's type
  registry knows it. No address, id, path or payload has a form that passes. Every template not named in this list
  keeps its placeholders and the signature it always had.
  🚨 **An instance on a build with this change reports router traffic under NEW signatures.** An issue or
  submission filed before it carries the old shared signature, which goes silent on that instance when it
  updates, whether or not anything was fixed. Read the new signatures, by message type and role, before
  closing one.
- **A resilience record names its pipeline, and nothing else of itself.** Polly logs every caller of the
  process under one category and one template, and a timeout event carries no exception and no frame, so the
  digest said that *a* pipeline had timed out and not which (MeshWeaver#8990). In a record of category
  `Polly` the `{EventName}`, `{PipelineName}`, `{PipelineInstance}` and `{StrategyName}` placeholders are
  replaced by their values, for example
  `Resilience event occurred. EventName: 'OnTimeout', Source: '-standard/deployment-report/Standard-TotalRequestTimeout', …`.
  These are identifiers fixed in code: the instance is the name the HTTP client was registered under. A value
  is accepted only as letters, digits, `-` and `_`, starting with a letter, at most 80 long; a host, an
  address, a path, an e-mail, a GUID or a sentence stays a placeholder (`ResilienceReport`). 🚨 So never build an HTTP
  client's name from data: a bare word passes that shape. And never put a dot in one: a dotted name has the
  shape of a host and is withheld, so a report reads `-standard/{PipelineInstance}/…` and names nobody
  (MeshWeaver#10361). The operation key and the result are never read.
  Each pipeline and strategy is a signature of its own, and a signature filed before this change goes silent
  when the instance updates, whether or not anything was fixed.
- **A refused compile names its cause and a digest of the package, and nothing else of itself.** When the
  compile watcher parks a type instead of compiling it
  ([Node Type Compilation](/Doc/Architecture/NodeTypeCompilation)), the digest used to say that *a* type was
  parked, hundreds of times, and never which or why (MeshWeaver#9037). In the two parking templates `{HubPath}` becomes
  `a type of package#1f3a5b7c` and `{Reason}` becomes `Cause: …`. The path and the reason text stay on the
  instance: a partition can be a person's home or a client's space, and a reason can quote an exception. The
  watcher states both parts in the record's event name (`CompileRefusalReport`), and the sender accepts only
  the causes below and eight hex digits.

  | Cause | What it means |
  |---|---|
  | `no-bundle-for-this-build` | A package's type that ran from a prebuilt build before. No bundle for the running platform build names it. Usual right after a platform update, until the package's new build arrives. |
  | `no-install-record` | The package declares a module version, but no install record names it: a leftover copy, or an install whose record is gone. |
  | `membership-unknown-bundles-not-all-read` | A bundle or publication could not be read, so it is unknown whether the type belongs to a package. |
  | `membership-unknown-bundle-search-timed-out`, `membership-unknown-bundle-search-faulted` | The same, because the search did not finish. |
  | `prebuilt-required`, `closed-type-set` | The instance is configured to run prebuilt builds only, or no types from the database at all. |

  `no-bundle-for-this-build` ends by itself when the bundle arrives, and it is still an Error: until then the type
  has nothing to serve and its pages show an error, and a bundle that never comes looks the same at first. It does
  not open an issue each time, because later reports of an open signature update the one submission.
  A declined bundle (`bundle-declined`) is a Warning, so it is not reported. The digest is the first eight hex digits of the SHA-256 of
  the package id in lower case: `printf %s feedback | shasum -a 256 | cut -c1-8`. Run it over the package list to
  find the package. Each package and cause is a signature of its own, not each type, so a boot that parks fifty
  types of one package is one finding with a count. 🚨 A signature filed before this change goes silent when the
  instance updates, whether or not anything was fixed.
- **No package names** in the summary — a count and a digest.
- **Nothing from an instance that opted out** (below), and nothing from an instance that is not
  registered: an unregistered mesh has no key, so it has no channel.

## Who collects, how often

**The instance collects about itself; the registry stamps what it authenticated.** Both halves live in
`MeshWeaver.PluginCatalog` on the consumer side and in the portal's registry endpoints
(`Memex.Portal.Shared/Api`, MeshWeaver.Plugins) on the registry side.

- **Heartbeat.** `RegistryTokenResolver` adds the `telemetry` field to every token exchange. The
  exchange is lazy — it happens whenever any registry call needs a token and the cached one is
  within a minute of expiry (15 minutes by default) — and the update reconciler's safety net
  (`PluginCatalog:ReconcileSafetyNetInterval`, 30 minutes) guarantees one at least that often while
  the instance runs. So a running instance is seen at least every half hour, and an instance that has
  not been seen for a day is **offline**. The package summary is read through `InstanceComboReader`,
  the one reader of what an instance carries, memoised for 30 minutes and bounded to five seconds:
  a token exchange is never held hostage by the inventory, and when the read does not answer the
  telemetry goes out with the previous summary.
- **Error digest.** One more `ILoggerProvider` (`ErrorSignatureLoggerProvider`) folds every
  `Error`/`Critical` record into the in-process `ErrorSignatureCollector`: at most 200 distinct
  signatures; when full, the oldest ALREADY-REPORTED signature is evicted, and when every held
  signature is still unreported the newcomer is dropped and COUNTED — a flood of distinct new errors
  is itself the finding. `InstanceErrorReporter` runs two minutes after the default install settled
  and then every `Telemetry:ErrorReports:Interval` (15 minutes), sending what is **new** (never
  reported) or **escalated** (the count doubled, or grew by a hundred) since the last digest a
  registry ACCEPTED — a refused or unreachable delivery marks nothing, so it costs a retry and
  nothing else. A digest carries at most 50 signatures, most frequent first, and at most 24 KB on
  the wire (`ErrorDigestPayloads.Bound`); the registry refuses a larger body before parsing it.
  One record is skipped on purpose: an Error logged with the event name `MeshWeaver.OwnTicket`
  (`ErrorSignatureLoggerProvider.OwnTicketEventName`). Its fault already has a ticket — a fleet
  alarm files a `Hosting/Issue` node per deployment and kind — and the digest, which keeps only the
  template, would fold every such alarm into one item that names neither. The line still reaches the
  log pipeline, and every other Error of that category is still collected.

**The signature on the log line.** `Telemetry:ErrorReports:PrintSignature=true` (off by default) ends the first line
of every collected record's console message with its signature: `… failed [sig 0123456789abcdef]`. A log watch
that reads the line then holds the same key as the registry, and one fault reported by both can end in one issue. The
line and the digest compute it in one place (`ErrorRecordIdentity`), so they agree for every record. The host's `simple`
console formatter keeps its name and layout; a record the digest skips is printed unchanged, and other formatters are not
touched. Turn it on only after the log watcher and the portal that files its incidents know the suffix: an older reader
takes it for message text, and its fingerprints change.

Both are presented with the same credential the instance pulls bundles with, so the registry files
everything under the instance it **authenticated**, never one the body claims — exactly as the
consumer inventory does.

## A process that died is reported by the next one

A process that dies takes its ledger with it, and one that is out of memory cannot be relied on to send
a last digest. Without more, a crash reached triage only as the connection errors its peers logged
([#9928](https://github.com/Systemorph/MeshWeaver/issues/9928)). So the **next** process of the same host
reports it, from the record every boot already keeps: `{Modules:Root}/boot/{host}.json` (`BootProgress`).

1. When `InstanceErrorReporter` starts, it **arms** the record: "this process will say how it ends".
2. On `ApplicationStopping` (SIGTERM, a rollout, a scale-down, the platform's own restart) or an orderly
   process exit, the process **stamps** the record, before the exit continues. On an unhandled exception it
   stamps the exception's type and the time instead.
3. The next process reads the record. **Armed and never stamped as stopped = it ended without a clean
   shutdown.**

The report is one `Critical` signature per exception type, *"A process of this instance ended without a
clean shutdown (build …)"*, with the exception type when the process could still write it, the build that
died, the count, and the first and last time. It carries no message, stack, log line or dump, and no dump
is opened. When no exception was recorded, the time is the start of the next process: an upper bound.

**An end at the memory limit says so** ([#10025](https://github.com/Systemorph/MeshWeaver/issues/10025)). The
kernel kills a container that goes over its limit without telling the process, and the container that replaces
it has a new control group, so nothing inside can read afterwards that it happened. An armed process therefore
reads its container's own accounting every two seconds and records when it is at the limit (90 % or more, not
counting file cache the kernel takes back by itself) and when it no longer is. An end without an exception
whose last reading was at the limit is reported as *"A process of this instance ended without a clean shutdown,
while its container was at its memory limit (build …)"*, a signature of its own. The report states that fact and
no size. It is a strong sign, not proof: the proof is the container's last termination reason, which the
control instance reads (`NodeEvents`). A process that goes from below the mark to over the limit between two
readings keeps the plain text. Off Linux, or without a limit, nothing is read.

**A crash loop is one signature with a count.** The count lives in the record, not in the process, and is
carried from boot to boot until a registry accepts it. The build is in the text but not in the signature,
so a loop that spans two builds is still one. The report goes out ten seconds after the record is read,
without waiting for the default install, because a looping process may not live long enough for the first
regular digest. Once accepted, it is not sent again until the next crash.

| Not reported | Why |
|---|---|
| A planned stop, whatever happens after the stamp | It was asked to stop. A liveness-probe restart that still shuts down in order is one of these. |
| An orderly exit with a non-zero code | A start-up gate that refuses to start returns from `Main`; it did not crash. |
| A missing, unreadable or older record | It says nothing about how that process ended. The next boot replaces it. |
| A host whose machine started after the process did | The machine went down, not the process. |
| A record whose process still runs | Two processes share one host name. |
| `Development`, a mesh without `Modules:Root`, an instance with reporting switched off | The record is not armed, or not kept. |

🚨 **What it cannot see:** a pod that crashed and was then **replaced** instead of restarted in place. The
record is keyed by host name, the new pod has another one, and an armed record of another host may belong to
a process that is alive. A death in the two seconds before the armed record is first written is missed too,
unless an unhandled exception caused it.

## Where it lands, who can read it

**The heartbeat** is four fields on the `MeshWeaverInstance` node, in the registering user's
partition. Its readers are the record's readers: the owner, and a global admin through the registry's
**Instance grants** admin tab, whose registered-installations grid now shows **Plan**, **Version** and
**Last online** beside the instance and its owner, most recently seen first. Last online renders in
the VIEWER's time zone with its age (`2026-10-27 11:15 (12 min ago)`); an instance unseen for a day
or more reads **offline since …**; a record that was never stamped reads **never**
(`LastSeenWording`). The stamp is throttled and single-flight on the registry — one write per
instance per ten minutes unless the reported version, commit, home URL or summary CHANGED, in which
case it is written at once — so a busy instance never turns its own record into the hottest node on
the mesh (the lesson of `ApiToken.LastUsedAt`).

**The error digest** lands on the registry as `Feedback/Feedback` submissions in
`Feedback/_Submissions`, one per (instance, signature), id `fb-err-{sha256(instance|signature)[..24]}`,
category `bug`, submitted by `instance:{instanceId}`, with the origin (instance id, reported version
and commit, home URL), the signature and its counts in the message — and the masked template, never a
line. From there the Feedback module's own hand-over delivers it to the control instance's triage
intake (`Hosting:ControlInbox:*`), where it becomes a `Hosting/Triage/feedback/…` item like any
person's feedback: the triage agent records a verdict and, for a defect, files the GitHub issue with
a severity. Whether anything then *fixes* it is the control instance's `Hosting:BugFix:Enabled`
and the bug pool's mode — triage classifies regardless; fixing stays off unless it is on.

**Dedupe on the registry.** A signature the instance reports again — a flapping error — does not
file a second submission: while the earlier one is still open (`New`/`Triaged`) the registry UPDATES
it (count, last seen, the version it was last seen on). The count is the LARGEST any one process reported, so
an unchanged number over several starts does not say that each start produced that many. Only once it was `Resolved` or `WontFix` does
a recurrence file anew, with a timestamp suffix, because a defect that came back after a fix IS a new
finding. The same signature from two instances is two submissions: the instance is part of the
identity, and "the same error on three instances" is what triage should see.

### Retention

The heartbeat is four fields that are overwritten on every stamp — nothing accumulates. Error
submissions follow the Feedback module's lifecycle and the triage items on the control instance
follow triage's. The in-process ledger is bounded (200 signatures) and dies with the process; the only thing that
outlives it is how the process ended (above), at most eight exception types per host.

## The trust model

- **Authenticated by the instance key, never by the body.** Both routes authenticate through
  `InstanceRegistryAuthenticator` exactly as a bundle pull does; a disabled instance (`IsDisabled`),
  a revoked key and an unknown key are refused with the same 401 before anything is read or written.
  Nothing in a telemetry body is used for authentication, authorization, routing or licensing — the
  version an instance claims decides nothing (floors are decided from the registry's own records,
  [Module Versioning](../ModuleVersioning)).
- **The registry executes nothing from a report.** A digest is data: it is masked, bounded, and
  written as a submission whose only consumer is a triage agent reading it as untrusted text. No
  field of it becomes a command, a path that is dereferenced, or a query.
- **Bounded on both sides.** Field lengths, signature count and body size are clipped by the sender
  and enforced by the registry (`BoundedBody`), so a misbehaving instance cannot grow a record or a
  partition.
- **Opt-out, never opt-in.** `Telemetry:ErrorReports:Enabled=false` switches the digest off on an
  instance; the default for a registered instance is on, because an installation nobody watches from a
  cluster console has no other way to say it is failing. The heartbeat has no switch: an instance that
  authenticates IS online, and the version it runs is what its registry needs to serve it correctly.
  The registry side has the mirror switch `PluginCatalog:ErrorReports:Enabled=false`, which refuses
  every digest with a 403 that says so.
- **Trusted-instance gating stays where it is.** The relayed submission reaches the control instance
  as feedback from the REGISTRY (a trusted feedback instance), so the origin instance's trust is not
  what admits it; what admits it is that the registry authenticated the sender and wrote the
  submission itself. The submission names the origin instance, so a reviewer can tell a client
  installation from an estate instance.

## Operating it

| You see | It means |
|---|---|
| **Last online: never** on an instance that is running | It has never exchanged a token since this shipped — it runs a platform older than the field, or pulls from no registry. Its consumer report (if it sends one) is at `{Ops}/ConsumerReports/{id}`. |
| **Version** blank, **Last online** fresh | An older consumer: it exchanges tokens but sends no `telemetry`. It will fill in when it rolls. |
| `[InstanceErrorReport] switched off (Telemetry:ErrorReports:Enabled=false)` at boot | Opted out; nothing is sent. |
| `[InstanceErrorReport] Skipped — no credential for this registry` | The instance holds no registry credential; register it (or set `PluginCatalog:Registries:N:Token`). |
| `[InstanceErrorReport] Refused — …/api/instances/errors: refused 403 …` | The registry has `PluginCatalog:ErrorReports:Enabled=false`, or the instance is disabled. Everything stays pending. |
| `[InstanceErrorReport] Sent — …: accepted {"received":3,"filed":1,"updated":2,"ignored":0}` | Three signatures went out; one is a new submission, two updated open ones. |
| `[InstanceErrorReport] N process(es) of this host ended without a clean shutdown …` at boot | The previous process of this pod died. The same reading goes to the registry as a `Critical` signature. |
| A `Feedback/_Submissions/fb-err-…` whose message counts keep rising | The error is flapping and still open; the submission is being updated, not re-filed. |

## Related

- [Deployment Inventory](../DeploymentInventory) — the full module report of an operator-run instance; telemetry is the small reading EVERY instance leaves.
- [Plugin Registry](../PluginRegistry) — the token exchange telemetry rides on, and the instance record it is stamped onto.
- [Instance Identity and Setup](../InstanceIdentityAndSetup) — what an instance is to its registry.
- [Incidental Findings](../IncidentalFindings) — the bug-triage intake ("dispatch") the error digests reach, and how a finding is filed by hand.
