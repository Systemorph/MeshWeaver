---
Name: MeshWeaver Architecture
Category: Documentation
Description: How the platform works under the hood — message-based communication, the actor model, partitioned persistence, reactive UI streaming, and AI agents
Icon: /static/DocContent/Architecture/icon.svg
---

<div style="background: linear-gradient(135deg, #0d47a1 0%, #1976d2 100%); border-radius: 18px; padding: 40px 34px; margin: 4px 0 30px 0; color: #fff;">
  <div style="font-size: 2.1rem; font-weight: 800; letter-spacing: -0.02em; line-height: 1.15;">Architecture</div>
  <div style="font-size: 1.05rem; opacity: 0.92; margin-top: 10px; max-width: 720px; line-height: 1.55;">
    The backbone of MeshWeaver: message-based communication, the actor model, partitioned persistence, access control, and UI streaming. Start here to understand how the platform works under the hood.
  </div>
</div>

MeshWeaver is a distributed platform for building data-driven applications with AI capabilities. A handful of principles hold the whole system together:

| Principle | What it means |
|---|---|
| **Data locality** | Process and render *where the data lives* — no unnecessary round-trips. |
| **Message-driven** | Every operation is a typed message routed through the hub; no direct object calls across boundaries. |
| **Type as data** | Node types live in the mesh, not only in compiled code — they can be authored, versioned, and released at runtime. |
| **Agent-ready** | AI agents reach everything through the same unified APIs as users — no special back-channels. |
| **Security-first** | Access control is validated at every read and write, not bolted on after the fact. |

## Platform overview

@@content/platform-overview.svg

## Core concepts

<div style="display: grid; grid-template-columns: repeat(auto-fit, minmax(240px, 1fr)); gap: 16px; margin: 20px 0;">
  <div style="border: 1px solid var(--neutral-stroke-divider); border-radius: 12px; padding: 18px;">
    <div style="font-weight: 700; font-size: 1.05rem;">Message-based communication</div>
    <div style="color: var(--neutral-foreground-hint); margin-top: 6px; font-size: 0.9rem;">Message hubs manage concurrency through the actor model and route messages across the mesh.</div>
    <div style="margin-top: 10px;"><a href="MessageBasedCommunication">Read more →</a></div>
  </div>
  <div style="border: 1px solid var(--neutral-stroke-divider); border-radius: 12px; padding: 18px;">
    <div style="font-weight: 700; font-size: 1.05rem;">User interface</div>
    <div style="color: var(--neutral-foreground-hint); margin-top: 6px; font-size: 0.9rem;">UI is generated where data lives, serialized to JSON, and streamed to the browser with two-way binding.</div>
    <div style="margin-top: 10px;"><a href="UserInterface">Read more →</a></div>
  </div>
  <div style="border: 1px solid var(--neutral-stroke-divider); border-radius: 12px; padding: 18px;">
    <div style="font-weight: 700; font-size: 1.05rem;">Agentic AI</div>
    <div style="color: var(--neutral-foreground-hint); margin-top: 6px; font-size: 0.9rem;">AI agents are first-class citizens that query the mesh for context and collaborate through messages.</div>
    <div style="margin-top: 10px;"><a href="AgenticAI">Read more →</a></div>
  </div>
  <div style="border: 1px solid var(--neutral-stroke-divider); border-radius: 12px; padding: 18px;">
    <div style="font-weight: 700; font-size: 1.05rem;">Mesh graph</div>
    <div style="color: var(--neutral-foreground-hint); margin-top: 6px; font-size: 0.9rem;">Hierarchical namespaces where data types attach at any level, with built-in semantic versioning.</div>
    <div style="margin-top: 10px;"><a href="MeshGraph">Read more →</a></div>
  </div>
  <div style="border: 1px solid var(--neutral-stroke-divider); border-radius: 12px; padding: 18px;">
    <div style="font-weight: 700; font-size: 1.05rem;">Access control</div>
    <div style="color: var(--neutral-foreground-hint); margin-top: 6px; font-size: 0.9rem;">Hierarchical, dimensional, and operation-specific permissions enforced on every read and write.</div>
    <div style="margin-top: 10px;"><a href="AccessControl">Read more →</a></div>
  </div>
  <div style="border: 1px solid var(--neutral-stroke-divider); border-radius: 12px; padding: 18px;">
    <div style="font-weight: 700; font-size: 1.05rem;">Deployment</div>
    <div style="color: var(--neutral-foreground-hint); margin-top: 6px; font-size: 0.9rem;">Run as a single-process monolith or an Orleans-based distributed mesh orchestrated by .NET Aspire.</div>
    <div style="margin-top: 10px;"><a href="Deployment">Read more →</a></div>
  </div>
</div>

## Topic map

Each theme starts with its introductory page, followed by related architecture topics.

<!-- 🚨 ONE ENTRY PER LINE, and it must stay that way (#3699).
     This map used to be a table whose cells each held the whole entry list on ONE line
     (the longest was 5,877 characters carrying 34 entries). Adding a page meant appending
     to that line, so two doc pull requests conflicted BY CONSTRUCTION however unrelated
     their subjects — and the failure was silent: keeping one side of the merge dropped the
     other side's page from the index, the page stayed reachable by URL, and
     DocumentationLinkIntegrityTest still passed because it checks that links RESOLVE, not
     that pages are LISTED. Appends now land on their own lines and git merges them
     unaided. ArchitectureTopicMapTest asserts both halves: every page under
     Data/Architecture/ is listed here, and no line carries two entries. -->

### Reactive core

- **Start here:** [Asynchronous Calls](AsynchronousCalls) — the no-`await` rulebook
- [Actor Model](ActorModel)
- [Turn-Loop Arrival Order](TurnLoopArrivalOrder) — a hub has TWO queues and a delivery moves between them at turn time, so a turn can be in neither when the last gate opens; the permutation names which message straddled the window, never which defect is live
- [Controlled I/O Pooling](ControlledIoPooling)
- [Subscription Ownership](SubscriptionOwnership) — a pending timer is a GC root
- [Silent Completion](SilentCompletion) — an empty completion is invisible to every timeout
- [AsyncLocal Across Scheduler Hops](AsyncLocalAcrossHops)
- [Initialization Gates](InitializationGates)
- [A Catalog's Loaded Signal](CatalogLoadedSignal) — "has the first listing arrived?" is a lock-free flag plus an `AsyncSubject`, never a `BehaviorSubject<bool>`: its replay to a new subscriber holds the gate its `Value` reader takes, which closed a lock-order deadlock and hung module discovery's first import
- [What the DataContext Init Time-Box Bounds](DataContextInitializationTimeout) — the 120 s box is nested three deep (data source → stream → type-source leg), a per-node hub's initialization is in practice ONE unbounded storage read, and the timeout now names the leg instead of guessing "a stuck NodeType compile", which cannot reach it
- [The Initialization Budget Ladder](InitializationBudgetLadder) — initialization is a nested wait and every level took the same 120 s constant; equal is not an ordering, so when the enclosing bound won the level that knew which wait starved was torn down as a recognised shutdown and recorded nothing. A hub born inside another hub's initialization now takes a strictly contracting rung — and HOSTED is not ENCLOSED, so a per-node hub keeps the full 120 s for its whole initialization while its own time-box, one rung in, reads 115 s
- [Retiring an Activation](RetiringAnActivation) — a transient init fault retires instead of latching; the gate is failed BEFORE the dispose, because two drains cannot be ordered by a comment
- [Stale State Until a Recycle](StaleStateUntilRecycle) — an activation serves what it bound and never re-reads it, so merged, sealed, rolled and restarted do not make a fix live at an address that is already up; what a `DisposeRequest` changes and what it provably does not
- [Aggregating Providers](AggregatingProviders)
- [Hub Disposal Model](HubDisposalModel)
- [Transient Node Probes](TransientNodeProbes) — a probe hub's own address is not a node
- [Executive Assistant Credential Reads](ExecutiveAssistantCredentialReads) — a turn that waits for a mesh read holds the queue that read's reply must travel through, and the timeout was rendered as "you never connected"
- [Bounds Must Be Ordered](BoundsMustBeOrdered)
- [Message-Based Communication](MessageBasedCommunication)
- [Streamed Responses](StreamedResponses) — a reply that arrives in parts: parts re-ordered by number, a silence bound restarted by every part, opt-in on both ends
- [A Request a Hub Sends to Itself](SelfAddressedRequests) — node CRUD is issued on the hub that executes it, so routing and the reply leg cannot lose it; what that leaves, and why an empty queue at the timeout proves nothing when the handler answers from a detached observable
- [Router Traffic Detection](RouterTrafficDetection) — the detector has two sites; the receiver names the two addresses, the origin names the call site, and a ratchet per tree keeps the seams adopted
- [No Static State](NoStaticState)
- [The XML Documentation Reader](XmlDocumentationReader) — how doc summaries are read for types and members (compiled NodeTypes included) without a process-wide cache, a lock, or pinning a collectible generation
- [The Routing Entry Point](RoutingEntryPoint) — every routed message pays an Orleans grain PLACEMENT; the two measured ways it fails and drops live traffic, and the case for a local routing service where a silo is co-hosted
- [Open Vocabularies Are String Constants](OpenVocabulariesAsStringConstants) — a persisted or module-extended vocabulary is `const string`, never an `enum`; it stays open for anyone to extend with their own constants, and resolution is a durable chain of rule nodes rather than a switch
- [Closed Hierarchies and Unions](ClosedHierarchies) — a C# 15 `closed` hierarchy or `union` only for an internal type that is never persisted, never read by in-mesh C# and never extended by a module; read it with a switch EXPRESSION, the only form the compiler checks
- [Observable Hub Pipeline (migration design)](ObservableHubPipeline)
- [Per-Hub TaskScheduler — Actor Isolation Across the Mesh](OrleansTaskScheduler)
- [Removing Hand-Woven Concurrency Gates](RemovingHandWovenGates)
- [Removing Observable-to-Task Bridges](RemovingObservableToTaskBridges)
- [Rx StartWith and Merge Take a Process-Wide Lock](RxStartWithProcessWideLock) — every `StartWith(value)` and `Merge` subscription registers an `AsyncLockScheduler` under one process-wide `Monitor` in Rx's `SystemClock`; a pool-stall capture caught 14 workers queued on it during a hub teardown burst, and the hub's hot paths use `StartWithInline` / `MergeInline` instead
- [A Bounded Fan-Out Must Not Recurse](BoundedFanOutStackSafety) — Rx's `Merge(n)` subscribes the next queued inner inside the previous one's `OnCompleted`, so synchronously-completing inners (a request from a hub at `ShutDown`, a `.Catch(→ Return)`) grow the stack per queued item until the process dies of an uncatchable `StackOverflowException`; `MergeBounded(n)` starts the next inner from a drain loop instead
- [JSON Serialization](Serialization)

### Reading & writing nodes

- **Start here:** [CQRS — Queries vs. Content Access](CqrsAndContentAccess)
- [Three Registries a Read Can Miss](ThreeRegistriesAReadCanMiss) — "the type is not registered" is three unrelated tables (the hub's type registry, the workspace's mapped collections, the reduce manager), so a guard that checks one while the read uses another passes having checked nothing; plus what a refusal and a recovery failure must NAME to be followed up
- [An Answer Nobody Gave Is Not Cached](AnswerNobodyGaveIsNotCached) — a synced chain replays its FIRST frame for the life of the process, and a provider that completes without an Initial is counted as an empty one, so a cold moment used to become a permanent false "absent"; the frame now names who never answered and an unanswered frame is delivered but not kept
- [The Query Fan-In's Stall Terminal](QueryFanInStallTerminal) — a provider that neither emits, completes nor errors used to starve the all-providers Initial gate for ever, with no error and nothing to grep; the merge now faults naming it, at a DERIVED rung strictly inside the permission fold's own budget, and every consumer that decides access already fails closed on it
- [Progressive Queries](ProgressiveQueries) — `MeshQueryRequest.Progressive` lets a caller that keeps consuming the stream take each partition's rows as that partition answers; opt-in, because many callers take the first Initial as the whole answer, and the settled result is the non-progressive answer
- [A Standing Watch Re-Opens After a Transient Fault](StandingWatchesReopen) — a subscription held for the process's life has no next caller, so it must re-open itself after a typed transient fault, bounded; and "no answer in time" has two shapes, the in-process timeout and the router's flattened one
- [MeshNode Stream Cache](MeshNodeStreamCache)
- [Update Queue Ownership](UpdateQueueOwnership) — one published queue per path, retained until accepted work settles
- [Request via Stream Update](RequestViaStreamUpdate)
- [Expressing a Write](ExpressingAWrite) — the four shapes a mutation can take (C# lambda, JSON Patch + text splice, full entity, other), which context may use which, and the lowering that keeps the fold owner-side
- [Data Access Patterns](DataAccessPatterns)
- [Data-Plane Messages Are Stream Plumbing](DataPlaneMessagesAreStreamPlumbing) — `GetDataRequest`/`DataChangeRequest` and their kin are the synchronization streams' wire format, not an API: read a node with `GetMeshNodeStream`, write it with `.Update`, create it with `IMeshService`; the inventory of every remaining caller, the per-kind recipe, the shrink-only ratchet, and the target of all five types `internal` to the data layer
- [Node Identity and Path Keying](NodeIdentityAndPathKeying) — `(namespace, id)` is the key and `path` is derived, so splitting a path positionally leaves the path identical while re-keying the node into a second row
- [Workspace References](WorkspaceReferences)
- [Content Chunk Navigation](ContentChunkNavigation)
- [Moving Nodes](MovingNodes) — a move relocates the node and everything that belongs to it, or it refuses
- [Copy Completeness](CopyCompleteness) — a copy asserts a set equality it never established; the two readings that turn a short enumeration from a silence into a number, and why the failure stops instead of rolling back
- [Moved-Node Redirects](NodeRedirects) — keeping links alive after a move
- [MainNode and Rebasing](MainNodeRebasing) — a `with { Namespace = … }` copy un-lists a node with nothing logged
- [Write Verdict Totality](WriteVerdictTotality) — a write whose base read ends empty answers nobody, and arms no deadline either
- [Reading a Base-State Timeout](BaseStateTimeoutCensus) — "no initial state arrived within 30s" has two causes with two different fixes; the census that says which, and how to read one off a running deployment
- [The Phantom Base After Owner Disposal](PhantomBaseAfterOwnerDisposal) — the owner echoes a merge BEFORE it flushes it, so a "never applied" NACK's re-attempt can find its own unpersisted write in the mirror, diff to nothing and report success
- [Conditional Writes Across Hubs](ConditionalWritesAcrossHubs) — on a node you do not own the lambda runs on YOUR mirror and ships a diff, so a field it decided not to write is absent from the patch and a concurrent write to it survives
- [Live Mirrors and the Change Feed](LiveMirrorsAndTheChangeFeed) — a write must not end its own streams
- [Stream Liveness and the Hub Reference](StreamLivenessAndTheHubReference) — a stream outlived the hub it held, and the contract said it could not
- [The sync/ Hub Population](SyncHubPopulation) — a `sync/` hub is one field of a stream and a subscription makes two of them; the only reaper of a Started one is an idle sweep the traffic keeps re-arming
- [A Hub That Pins Its Own Cache Entry](AHubThatPinsItsOwnCacheEntry) — on Orleans every activated hub held the cache's live view of its own path for life, so the entry never released, its heartbeat kept the grain alive, and the loop closed; the one-shot own-node source that opens it
- [The Evicted-Stream Retention](EvictedStreamRetention) — a change-feed eviction parks a remote stream and `ReclaimIfUnheld` refuses to dispose one that carries no lease entry, so every unleased call site retains one stream, and two `sync/` hubs, per change event
- [The Read Path Minted a Hub Per Read](ReadPathStreamMinting) — a live in-process census decomposed a replica's `sync/` hubs into their holders and pinned the growth on the read path: a constant configuration took `GetDataRequest` out of the stream cache, so every read left a permanent hub behind (six reads, six hubs, measured on the running portal)
- [A Reference That Cannot Be a Key](AReferenceThatCannotBeAKey) — the same defect through the other door: a record whose member is a collection is compared BY REFERENCE, so the reference can never hit the stream cache at all; every one of a replica's 311 `sync/` hubs attributed to its minting stream, and the duplicates split into "cache bypassed" and "key unhittable" by comparing the reference objects on the heap. Carries the census script, because the last two were lost
- [A Release Refused at the Source](AReleaseRefusedAtTheSource) — the other direction: why the population never DRAINS. An `UnsubscribeRequest` is the only thing that ends an owner-side `sync/` hub, and on the hub-teardown route the subscribing hub is in `DisposeHostedHubs` by construction when it is posted, so the teardown guard refused it at the source and the owner was never told; the `IReleasesRemoteState` marker and forwarding through captured parents to a surviving ancestor, preserving the fully qualified sender
- [The Recursive-Delete Drain](RecursiveDeleteDrain) — the plan is a snapshot the removals may exceed, the completion check must include the ROOT, and the stage bound measures progress, not duration
- [Deleting What Is Already Gone](IdempotentDelete) — an absent node already satisfies the delete's postcondition, so the delete succeeds and reports that it removed nothing; why checking existence first cannot close the race, and which absences are still failures
- [Business Rules & Calculations](BusinessRules)
- [Data Versioning Strategies](DataVersioning)
- [Mesh Graph Architecture](MeshGraph)
- [MeshNode Versioning](MeshNodeVersioning)
- [Query Provider Parity](QueryProviderParity)
- [A Failed Read Is Not An Absent Node](AFailedReadIsNotAnAbsentNode) — a store fault caught inside a query provider arrived downstream as a COMPLETE answer, so a read that failed reported a node that does not exist and a per-node hub was refused over a working node; the one provider-side verdict that closes it, why it folds into `SilentProviders` instead of adding a second decider, and the two sides a test of it must have
- [Search Coverage and Refusal](SearchCoverageAndRefusal) — the `search` tool answered an unanchored query with a clean 0 for nodes it returned when anchored; it now refuses a query that names no partition and declares no fan-out, and every envelope carries `coverage.partitions` — the denominator a zero is read against
- [Query Result Scoring](QueryResultScoring)
- [Reading a Write Verdict](ReadingAWriteVerdict)
- [Satellite Entity Patterns](SatelliteEntityPatterns)
- [Satellite Node Patterns](SatelliteNodePatterns)
- [Repairing a Stale MainNode — When the Broken Field Guards Itself](StaleMainNodeRepair)
- [Repairing a Markdown Body Stored Under the Wrong Key](MarkdownBodyKeyRepair) — a Markdown node whose body sits under `body`, `markdown` or `text` renders as Unreadable because the record refuses to bind it; the detection-driven repair moves the body under `content` without guessing
- [Synced Mesh Node Queries](SyncedMeshNodeQueries)
- [Update Validators See Typed Content](UpdateValidatorsSeeTypedContent)
- [Content Is Validated Against Its Declared Shape On Write](ContentSchemaOnWrite) — content that cannot bind to its NodeType's declared content type was stored verbatim and then read as absent everywhere; the two shapes the write boundary refuses, the narrow rule that keeps legitimate writers landing, and the wire-boundary residue it does not close
- [The /api/mesh REST Contract](MeshRestApiContract) — a 200 carries the verb's JSON document and nothing else; a sentinel answer is a non-2xx JSON envelope naming the sentence and its kind

### Storage & partitions

- **Start here:** [Postgres Schema Architecture](PostgresSchemaArchitecture)
- [Partition Storage Routing](PartitionStorageRouting)
- [Storage Bindings](StorageBindings) — where a partition keeps its data: zero bindings = the instance default; a binding at `{partition}/_Storage` (global: `Admin/_Storage`) picks or creates a container in one of the instance's pre-configured stores, validated on the node; the resolver every storage consumer asks; the Storage settings section
- [Partition Teardown](PartitionTeardown) — deleting a partition ROOT drops its backing store; keyed on the node's SHAPE, never its NodeType
- [Partition Storage Hubs](PartitionStorageHubs)
- [Partitioned Persistence](PartitionedPersistence)
- [Storage Adapter Implementation](StorageAdapterImplementation)
- [Change-Feed Isolation](ChangeFeedIsolation) — one throwing subscriber must never starve the others
- [Change-Feed Gaps](ChangeFeedGaps) — a reconnected LISTEN session has lost every commit in between; the backend declares the gap and each cache re-reads its authoritative state (Plugins#3000)
- [In-Memory Child Index Consistency](InMemoryChildIndexConsistency) — a listing taken while the in-memory store re-indexed came back short, a synced query cached it for good, and one NodeType's compile then failed on files that were there; the three rules that keep a reader from ever seeing a half-built index, and how it composes with the mid-install judgement race (#4280)
- [A Container Registry in Memex](ContainerRegistryInMemex) — the fleet's own registry at cr.meshweaver.cloud (a separate distribution + docker_auth service), the bootstrap circularity that keeps the hosting instance's boot image off it, and the in-portal mirror that was built, never wired, and deleted (#4066)
- [Static Repo Import](StaticRepoImport)
- [The Prune Requires a Complete Listing](PruneRequiresACompleteListing) — an import prunes on "absent from the source ⇒ deleted"; a truncated GitHub tree arrives as HTTP 200 and turns every unread file into a deletion
- [Import Write Ordering](ImportWriteOrdering) — a NodeType lands before the instances that name it
- [Import-Side Content Degradation](ImportSideContentDegradation) — a typed file whose own parser is absent on the importing host lands as Markdown with its configuration discarded, and the read-side degradation instrument is blind to it by construction, because the content it wrote types perfectly (#4319)
- [Vector Search](VectorSearch)
- [Durable But Unreadable](DurableButUnreadable) — a write that is acknowledged, versioned and invisible
- [Read After Write Across Hubs](ReadAfterWriteAcrossHubs) — a write's terminal means the node is readable from any hub; why it was not (two owner streams)
- [Instance-Key Resolution](InstanceKeyResolution) — the registry reads an instance key through live mirrors, never a per-request point read
- [Cross-Schema Fan-Out Elimination](CrossSchemaFanOutElimination) — an unanchored query is a lock bomb; the census and the per-caller plan
- [Addressed Notifications](AddressedNotifications) — plan 1 worked out: deliver a notification to its addressee so the bell reads two schemas, not 199
- [Content Indexing Activation](ContentIndexingActivation)
- [Document Parts](DocumentParts) — logs, transcripts and files as one Document node plus indexed DocumentPart nodes in their own partition table, written chunk by chunk
- [Cross-Instance Mirror](CrossInstanceMirror)
- [Data Synchronization and CRDT](DataSyncAndCrdt)
- [Setting Up Data Sync](DataSyncSetup)
- [DatabaseBackups](DatabaseBackups)
- [Declarative export and import](DeclarativeImportExport)
- [Tolerant YAML](TolerantYaml) — the platform reads YAML with its own reader: YAML syntax, JSON semantics — keys case-insensitive, unknown keys ignored, scalars converted between kinds, a `: ` inside a value read as text — and one exception type with a position when the text has no single reading
- [Syncing a Space with GitHub](GitHubSync)
- [What a Green Build Costs a Synced Space](GitSyncTriggerCost) — one field decided whether a delivery was free or a full clone, and it is deliberately frozen while an import does not converge; the second, weaker pointer that makes a settled source free again, and why the skip needs the verdict to be FINAL and not merely recorded
- [When a Publication Seal Stops Advancing](PublicationSealStarvation) — a Space converges on a green build only while the publication sealed for THIS instance's framework identity keeps reaching the built commit; when the instance's identity and the lane that publishes for it drift apart that condition stops being satisfiable, and until the hold was recorded on the node a held source was byte-identical to a settled one
- [The Import Marker Records Convergence](ImportMarkerRecordsConvergence)
- [A Content Verdict Is Per Node](AContentVerdictIsPerNode) — one unstorable byte in one file earned a partition-wide "these bytes cannot import" verdict and took every instance action offline for an evening; where the refusal is remembered now, and what an import must name when it loses a node
- [A Parked Type Names the Import](AParkedTypeNamesTheImport) — a NodeType failing on `CS0246` for a symbol whose file is plainly in git is an IMPORT state, not a code one; how the compile failure is joined to the import that lost the file, why the join is scoped to the types that actually reference it, and the three answers it keeps apart so an import is never accused of a deletion it did not make
- [Instance Sync — bi-directional space replication between MeshWeaver instances](InstanceSync)
- [Managing Partition Sync (Admin Guide)](PartitionSyncGuide)
- [Static Node Providers](StaticNodeProviders)

### Security

- **Start here:** [Access Control](AccessControl)
- [Granting Access](GrantingAccess)
- [AccessContext Propagation](AccessContextPropagation)
- [Query Identity](QueryIdentity) — an unstamped read answers as Anonymous, which reads as absence
- [Participant Ingress](ParticipantIngress) — SignalR and gRPC forward any delivery to any address with a client-written envelope; mesh infrastructure is `[InfrastructureOnly]`, every ingress delivery is stamped, and the receiving hub refuses a stamped infrastructure message (`SaveMeshNodeRequest`, partition storage, compile triggers) before any handler runs
- [Owner Injection](OwnerInjection)
- [Stamped Fields](StampedFields) — a NodeType declares content fields only its instances' own hub may write; every client patch, synced write-back and create that would set or change one is refused, naming the field
- [The Sender Is the Posting Hub](SenderIsThePostingHub) — `hub.Post` stamps the sender with the posting hub's address and overwrites one the caller wrote, so a sender-keyed guard cannot be passed by naming another hub; the one carried exception and the hand-built-envelope gap
- [Authorize as Caller, Execute as System](AuthorizeAsCallerExecuteAsSystem) — a control-plane operation checks the caller's access explicitly when the request is written and again before it runs, then executes as System; never depends on the caller's RLS reach mid-execution
- [Sole-Maintainer Approval](SoleMaintainerApproval) — every approval is four-eyes except the installation's declared maintainer approving their own request: one rule for instance actions, operation requests and governed-activity signatures, stamped and shown, plus the approvals inbox that approves in bulk through each item's own path
- [Approval Step-Up](ApprovalStepUp) — every approval re-proves presence before it counts: Entra ID step-up (`prompt=login` + a Conditional Access authentication context with phishing-resistant strength) for Microsoft accounts, the portal's own passkey otherwise, TOTP only where no passkey is possible; one sealed, single-use receipt bound to (user, action, hash) that every approval path consumes server-side; declared per deployment record, off until declared, and the exact Entra admin steps
- [Permission API](PermissionApi)
- [Role Checks](RoleChecks) — `hub.HoldsRole(path, role)`: the live "does this viewer hold role R here?" answer, read from the same role fold the permissions come from (scope chain, inheritance, group membership, Denied wins); how a Process move is hidden and refused without its role
- [Declared Access Grants](DeclaredAccessGrants) — a deployment record's `accessGrants` (scope, role, and a user, a group or every member) computed into `AccessAssignment`s the permission fold already reads: never stored, so dropping one from the record drops it, no governed grant is touched, and an undeclared role is refused by name
- [Settings by Owner — the Instance, Person and Node Apps](AdminApp) — every settings tab lives in the app of the thing it changes: `/Admin` (the instance, titled with its name, platform admins only), `/{user}/Settings` (the person, titled with their name, the owner only) and a node's Actions → Settings…; the mapping of every tab, the module API, the redirects that keep old links working, and the Inbox app every user gets
- [In-App Extensions](InAppExtensions) — packages that extend an app instead of being one: the Threads app's harnesses and model providers, the person app's signing authority; `hostedIn` + `extensionSlot`, the Store's Extensions shelf (Get or Buy there is the in-app purchase), and the `PersonApp` contribution gated on `requireAddressAccess`
- [Domain Configuration Apps](DomainConfigurationApps) — configuration and secrets live in the app that owns their domain (AI, Databases, Sign-in, Email, Payments, Integrations), never as panels on the Deployment record page: the fleet apps on the control instance per deployment, the instance-scope tabs in each Admin app, what each reads, writes and gates, and how a change reaches the portal
- [Invitation-Only Onboarding](InvitationOnlyOnboarding)
- [Service Identities](ServiceIdentities) — non-person principals (an integration, a bot, a CI job) with their own `mw_` tokens: created by a global admin in the Admin partition, granted like any subject, audited under their own `svc-…` id, revoked with every token at once, and never a global admin
- [Instance Identity](InstanceIdentity) — an instance signs in to another as itself: its registration key buys a one-hour token of the service identity linked to it, with full rights in the spaces declared for it and none elsewhere; setup, cutting a machine off, and the rules that keep the key safe
- [Account Lockout](AccountLockout) — a platform administrator locks a person out of the instance: sign-in, tokens, open sessions and agent runs refused, no effective permission anywhere, nothing deleted — and an unlock gives the account back unchanged
- [Token Validation Hot Path](TokenValidationHotPath) — why an unavailable token check must never read as a sign-out (the MCP scheme's own 401 challenge), the per-replica cache and direct store read that keep validation off an unanswered hub hop, and readiness defined as "this replica can authenticate a token" (a sampled canary, three failures to leave rotation)
- [The User Directory Opens at Start](UserDirectoryOpensAtStart) — why every new pod's first signed-in request met an empty user directory, why the directory now opens when the application starts, and the `user_directory` roll gate that keeps a pod out of the Service until its first snapshot
- [The Redirect-Target Contract](RedirectTargetContract) — every `returnUrl` sink validates local-only, so every source must mint local; a wrong source is refused rather than followed, which costs the whole flow and logs nothing
- [Logon Actions](LogonActions) — per-user work at logon, run as the user
- [Unanchored Security Reads](UnanchoredSecurityReads) — why the permission fold reads mesh-wide, and why pinning it to the viewer's partition is a silent revocation-fails-open bug
- [A Denial Is an Answer](DenialIsAnAnswer) — a check on a hub with no evaluator grants Permission.All, and a refusal the mesh decided is rendered, never raised
- [PublicRead and Denies](PublicReadAndDenies) — a Public/Anonymous deny under a `PublicRead` policy is honoured by the SQL read path and ignored by the C# evaluator; what that split exposes, and what each remedy costs
- [In-Mesh Impersonation](InMeshImpersonation): who may act as the platform. These are the log-only guards on code the mesh compiles at runtime and on gate deliveries over the trusted gRPC port, the blast radius measured across the fleet, what the runtime guard cannot see (tail calls, delegates, hand-built contexts), and the options for closing it
- [Who Owns a Partition's Access Shape](PartitionAccessOwnership)
- [Partition Ownership Resolution](PartitionOwnershipResolution) — the four create-path checks that ask whether a NodeType owns its partition, what one resolution costs for a type declared in mesh content, which of them share ONE view and which deliberately keeps its own, and how a nested instance of such a type is refused from the definition's durable row without activating the type's hub
- [Protected Segments on a Public Partition](ProtectedSegmentsOnAPublicPartition) — a partition that is public except for one inbox cannot be expressed with `PublicRead`: the C# evaluator and the SQL projection resolve a deeper deny under it differently, so the segment reads by exact path and is absent from every listing. The grant shape both folds agree on, why a read cap is a blackout rather than a gate, and why the boot heal may never retire a deny it could not have written
- [Secret Sealing](SecretSealing) — how an installation hands a secret to its control instance as ciphertext only: an ECDH P-256 (with ML-KEM-768 where both sides have it) + HKDF-SHA256 + AES-256-GCM envelope sealed to the control instance's published key, bound to the deployment and object, hostile input refused before decoding, and rotation that keeps every outgoing key for its own window
- [Secure Development Framework](SecureDevelopmentFramework) — how production and development are separated when the platform is delivered into a client's own environment: a ringfenced client estate, a narrow interface, a consultant environment that never touches production data, and who approves what
- [OWASP ZAP Scan — 3.0.0 (6 September 2026)](SecurityScan_3_0_0)
- [OWASP ZAP Scan — Every Release](SecurityScanning)
- [Content-Security-Policy — No Inline Script](ContentSecurityPolicy) — the portal's `script-src` moves from `'unsafe-inline'` to a per-request nonce: the strict policy, the nonce on the shell's own scripts, the `/api/csp-report` endpoint, the declared ReportOnly/Enforce switch, and what remains before enforcement

### Threads, activities & AI

- **Start here:** [Thread Operations](ThreadOperations)
- [End Vision — Jobs, Durable Streams and Document Ingestion](DocumentIngestionEndVision) — the architecture decided on 2026-10-03 (every activity a job in a queue on control, streams as nodes, triage that acts, document ingestion) and THE plan, with its executable e2e specs
- [Thread Supervision](ThreadSupervision) — a round ends stamped, whatever failed; the one death the hub cannot cover is its own, and the supervisor, dispatch pool and `Admin/Threads` queue page that cover it
- [Agent Task Collaboration](AgentTaskCollaboration) — launch shared work only through `start_collaboration`; participant effort, harness, and model are creation-time settings, not follow-up-message overrides
- [Thread Execution Streaming](ThreadExecutionStreaming)
- [Activity Control Plane](ActivityControlPlane)
- [Action-Link Contracts](ActionLinkContracts) — the neutral invocation, handler and recipient contract modules share, and the durable action reference an activity keeps after its execution hub has unloaded
- [Activity Mirror Release Lifetime](/Doc/Architecture/ActivityMirrorReleaseLifetime)
- [Activity Operations](ActivityOperations)
- [The Communication Hub](CommunicationHub) — one participant registry, one message-type family (approvals, notifications, information requests) and the master-plus-copies fan-out that keeps every inbox query anchored to one schema
- [Notifications](Notifications)
- [Notification Retention](NotificationRetention) — the platform's first data-retention pass, and why it is a logon action
- [Data Retention](DataRetention) — the configurable retention of activities, version history and log-entry rows: per-instance config keys, per-partition rules (pricing tiers), and the bounded sweep that applies them
- [Agentic AI](AgenticAI)
- [Script Execution](ScriptExecution)
- [Agent Framework Stores — mesh nodes behind Microsoft's abstractions](AgentFrameworkStores)
- [Centralized speech — Whisper Swiss German as a container](CentralizedSpeech)
- [OCR Service — local Tesseract in the cluster](OcrService) — the default OCR engine: Tesseract 5 with eng/deu/fra/ita/ind + osd baked in, language detection, no egress, disabled until an instance's record turns it on
- [Local Model Service — Ollama in the cluster](LocalModelService) — the fleet's self-hosted model service: qwen3.6 (image recognition/OCR, translation, summaries) and bge-m3 (embeddings) baked in, OpenAI-compatible at /v1, no egress, disabled until an instance's record turns it on; worked examples per job
- [Email Ingestion, Channels and Notifications](EmailIngestionAndNotifications)
- [Event Subscriptions — the durable 'when THIS fires, run THAT' engine](EventSubscriptions)
- [Foreign-Language Bridge (Python, Bun/Node) over gRPC](ForeignLanguageBridge)
- [Foreign-Language & Cross-Platform Integration](ForeignLanguageIntegration)
- [Model Providers and BYO Credentials](ModelProviders)
- [On-device voice — Whisper + Swiss German](OnDeviceVoice)
- [Voice model distribution — where a 547 MB CC BY-NC model may live](VoiceModelDistribution)
- [Python Code Nodes](PythonCodeNodes)
- [Script Execution — Try It](ScriptExecutionDemo)
- [Sending Email](SendingEmail)

### UI

- **Start here:** [User Interface](UserInterface)
- [Blazor Data Binding](BlazorDataBinding)
- [Editor Field Keys](EditorFieldKeys) — the node-content editor binds by JSON key, so a rename behind `[JsonPropertyName]` or a value the serializer drops discards what an admin set, silently and permanently
- [Per-Tab Session State](PerTabSessionState) — a node is shared by every tab of one account, so "which page is this viewer on" and "navigate ME there" can never live on one
- [Blazor Async](BlazorAsync)
- [Available Controls](UserInterface/AvailableControls)
- [Node Page Provenance](NodePageProvenance) — the landing page carries "who wrote this, and when" by default; declining it is a sentence, not an absence
- [Menus as Data](MenuAsData) — re-word a menu without a build
- [The Menu Contribution Boundary](MenuContributionBoundary) — what may be data, what stays compiled
- [Markdown Fence Extensions](MarkdownFenceExtensions) — the platform emits a marker, the clients hydrate it; a new fence is always a two-repo change
- [Localization](Localization) — the viewer's language, resolved explicitly, never from ambient culture
- [Chrome and Content Language](ChromeAndContentLanguage) — ownership decides the language, and in-flow chrome minimises words
- [Localized Refusals](LocalizedRefusals) — a `*Response.Error` is a wire field and stays English; the activity transcript is the surface a viewer reads
- [The Supplied Navigation Rail](SuppliedNavigationRail) — a module supplies its own left-hand index, and core renders it in the order the module gave
- [The Apps Home](AppsHome)
- [Content Favicon Rasterization](ContentFaviconRasterization)
- [Controls That Cannot Fail](ControlsThatCannotFail)
- [Catalog Action Identity](CatalogActionIdentity) — a retained click keeps its package when the catalog refreshes
- [Link Previews](LinkPreviews)
- [Public Web Presence](PublicWebPresence) — one public host, a body in the first response, a sitemap that descends to every page a stranger may open
- [A Zero-Root Sitemap Is an Assertion](AZeroRootSitemapIsAnAssertion) — the sitemap projected the tri-state anonymous gate onto a bool because omitting ONE undecidable page states nothing; omitting every root produces a 200 that says the deployment publishes nothing, so an empty surface nothing decided is now 503 and a partial one is still published
- [Local-First Client & Bootstrap](LocalFirstClient)
- [PDF Export — one browser, two fidelities](PixelFaithfulExport)
- [UI Extensibility](UiExtensibility)

### Node types

- **Start here:** [Adding a New Node Type](AddingANewNodeType)
- [A Typical NodeType](ATypicalNodeType) — `Budget`, shipped beside the page: the files (NodeType json, `Source/`, `Test/`), the rules, how the bake and the gate compile it and EXECUTE its Tests area on every pull request, what green means, and the traps already paid for — with the live run embedded
- [NodeType Supersession](NodeTypeSupersession) — a retired NodeType names its successor and how its content maps; an instance re-types itself when its hub next activates, which removes the migration script, converges LAZILY and therefore still needs a sweep, and requires the migrating activation to recycle itself
- [Creatable Types](CreatableTypes) — what may be created under a node: the one provider the Create form asks, what a parent NodeType restricts, what it extends, and why a parent that declares nothing must never narrow the menu
- [Retiring a NodeType](RetiringANodeType) — the prune keeps the definition and deletes its sources
- [Dangling NodeTypes](DanglingNodeTypes) — a node whose type resolves to nothing, and the two write paths that allowed it
- [Node Type Compilation](NodeTypeCompilation)
- [NuGet Runtime Assets](NuGetRuntimeAssets) — a NodeType's `#r "nuget:"` package compiles against `lib/` but loads `runtimes/<rid>/lib` for the running RID (Microsoft.Data.SqlClient's `lib/` is a platform stub), resolves `runtimes/<rid>/native`, and binds any dependency the host already ships to the host's copy
- [Closed Type Set](ClosedTypeSet) — `Mesh:ClosedTypeSet=true`: a process activates only the NodeTypes its image registers in code; a database-defined type is refused at activation, never enumerated by the sweep, never adopted and never compiled — the property the dedicated control instance's readiness rests on
- [Mount-Relative Source Queries](MountRelativeSourceQueries) — a cross-type `shared=@…` source reference is authored mount-relative, so the resolver asks for the mount-anchored spelling too; resolved verbatim under an import prefix it matched nothing while the type's own rebased query did, so the merged set stayed non-empty, no emptiness check could fire, and Roslyn reported a genuine-looking `CS0246` about present content. Also: the four `CS0246` shapes a reader has to tell apart from the source-discovery block
- [Who Owns a NodeType Member](NodeTypeMemberOwnership) — the repo owns the definition, the mesh owns the compile state, and the mask that encodes it was pinned in ONE direction: four runtime-state members were missing from it, one spelled outside the naming convention meant to catch them. The three guards, and why a member the mesh writes may still have to stay unmasked
- [Compile Cache Input Freshness](CompileCacheInputFreshness) — verify the captured input before reusing a DLL that finished after a source edit
- [Execute-Time Interlock](ExecuteTimeInterlock) — a build proven stale is never armed
- [Emit Reference Capture](EmitReferenceCapture) — bounded, opt-in CI evidence for runtime compiler failures
- [Graph / Compiler Layering](GraphCompilerLayering) — the four assemblies, the cycle, and the full-MVID size rule
- [Toolchain Re-evaluation Lane](ToolchainReevaluationLane) — why a toolchain change stopped rebaking the world
- [The Dependency Record Floor](DependencyRecordFloor) — a record's module entry says "I need at least X", not "I need exactly this build"; the MVID pin that could not converge because Roslyn hashes absolute source paths, the two-replica recompile ping-pong it produced, and the four things the floor deliberately does not relax
- [Reading a Module's Stamp](ReadingAModuleStamp) — reading ONE assembly-level attribute through reflection resolves the type of ALL of them, so a module with a private dependency killed the version read with a nine-frame reflection stack naming nothing; the metadata read that fixes it, and the measurement (23 of 24 declared modules carry a module attribute — `MeshWeaver.Maps` carries none) that says module-ness is a deployment fact, not a property of the bytes
- [An Unloadable Build Is Never A Silent Default](AnUnloadableBuildIsNeverASilentDefault) — a recorded build that does not LOAD in this process used to bind the mesh default configuration for the grain's whole life; the always-activated Hosting/PlatformBuilds hub that ran twenty hours without its inbox, fleet watch and build queue while its record read Ok, and the two hypotheses (a missing module, "a restart activates it") the measurements refuted
- [A Reader Never Deletes A Shared Build](AReaderNeverDeletesASharedBuild) — the loader deleted every store build older than the running framework DLL, so the first replica of each roll removed the current compatible builds from the shared volume; the per-roll recompile wave, the Store/Plugin "stuck AGAIN" boot window and the shared-volume "DIFFERENT build" refetch refusals were that one delete (residues found verifying #6161 and #6052, not their resolution)
- [Producer Determinism of the Dependency Record](ProducerDeterminismOfTheDependencyRecord) — the same content must stamp the same record however the producer reached its bytes; the disk-cache hit that shipped a weaker guard, and why the digest is persisted beside the bytes rather than recomputed
- [Rebake Waves](RebakeWaves) — why a roll rebakes the world anyway, and what one rebake writes
- [Source-Set Establishment](SourceSetEstablishment) — a resolved source set of ZERO is ambiguous, and only the type's own persisted snapshot tells "owns no Code" from "the discovery pass came back short"; the boot that resolved 91 fewer Code nodes than its neighbours and held a portal out of rotation for the startup probe's full three hours
- [Missing Declared Sources](MissingDeclaredSources) — emptiness measured on the UNION is invisible for any type that also draws on a shared library; the NodeType whose own Source subtree was gone, reported itself as broken C#, and had the identical doomed compile taken again on every boot for four days
- [Compiled Against A Platform The Instance Does Not Run](CompiledAgainstAnotherPlatform) — the source compile gate ran and PASSED: it compiles against the platform CI is about to ship, while the receiving instance is still on an older image. Six NodeTypes on the public instance stopped compiling forty minutes after that satellite merge; why the prebuilt was declined and Roslyn ran, and why the `CS1061` localizes the fault to the platform surface without saying which side moved
- [Install-Time Prebuilt Adoption](InstallTimePrebuiltAdoption) — the only lane that serves a package installed AFTER boot, and the four answers its zero must keep apart because a silent non-adoption reads exactly like a successful one
- [Adoption and the Sweep Count Different Things](AdoptionAndTheSweepCountDifferentThings) — the cold boot that adopted 78 prebuilt assemblies and then reported 5, with nothing wrong on the share: what each instrument counts, why the sweep could not see its own process's writes, and the node-version ordering that keeps the fix from becoming a stale serve
- [An Adoption That Changes Nothing Writes Nothing](AnAdoptionThatChangesNothingWritesNothing) — a prebuilt adoption that would leave the build unchanged uploads nothing and writes nothing, and two bundles offered for one NodeType converge instead of replacing each other: the version churn of #6038, its measurement, the rule, and how to check it holds
- [A Census That Counts Must Name](ACensusThatCountsMustName) — the one past-RLS census counted a permanently-broken NodeType and dropped its path one call before publication, so its output read as clean; where the identity was lost, what a PUBLIC census may name (the partition, never the node title), and how to tell a fix that is merged from a fix that is running
- [Dynamic Content Type Registration](DynamicContentTypeRegistration) — a dynamic NodeType's content CLR type registers only as a side effect of one of its INSTANCES activating in this process, so a type this replica adopted rather than compiled is untypeable here with a perfectly usable assembly, a clean bake and a clean census; the instance-count discriminator, the disjoint instrument sets that falsify “the bundle was declined”, and why closing it from the degrade seam drives an adopted type into a compile and re-stamps a record the whole deployment shares
- [Denied Is Not Absent](DeniedIsNotAbsent) — a Forbidden that a read discards comes back as the thing being MISSING, so the operator announces a node pool, an Ingress or a ConfigMap is absent when it was merely not permitted to look; the three answers a read owes its reader, why fixing the sites a report names does not sweep the defect, and the gate that makes the next one red
- [Import Write Ordering](ImportWriteOrdering) — type before instance, and what a foreign type does
- [Language Services](LanguageServices)
- [Extensible Defaults](ExtensibleDefaults)
- [Build coordination — the Build node protocol](BuildCoordination)
- [Build Identity Admission](BuildIdentityAdmission)
- [The Build Process — compile and test as a dependency cascade](BuildProcess)
- [Dependency Graph](DependencyGraph) — the forward edges a NodeType compile actually USED, extracted by Roslyn and stored once per environment at `{NodeType}/_Dependency/Forward`, and the reverse closure ("who depends on X") answered through the query surface: a trigger-maintained closure table on Postgres, the same answer walked in memory elsewhere
- [What a Pull Request Rebuilds](BuildScopeNarrowing)
- [The Build Server](BuildServer)
- [Build Hosts](BuildHosts) — one warm host per release channel (`build-latest`, `build-stable`): the follow lane that streams a stage's log into the Actions log, the host runner, the build-host chart, and how core's CD hands build-latest each set it arms
- [Deploy, Test the Deploy, Switch Latest](DeployTestSwitchLatest) — DESIGN, the target build shape: each platform set is deployed as its own versioned build-server deployment `build-<version>`, the suites run ON that deployment, and only a green one becomes `latest`, the switch that makes a set available to modules; packages build against `latest` unless an authored upper cap forbids it, and a cap is debt tracked daily
- [The Compile Program — State of Record](CompileProgramStateOfRecord)
- [Content-Type Registration](ContentTypeRegistration)
- [Import-Side Content Degradation](ImportSideContentDegradation) — the OTHER half: content degraded at IMPORT rather than at read. The `/health` `content-types` census cannot see it, because an import-degraded node holds a plain `MarkdownContent` whose `$type` resolves perfectly on every replica
- [NodeType Catalogs (shipping instances of a NodeType)](NodeTypeCatalogs)
- [NodeType Release Redesign](Postmortems/NodeTypeReleaseRedesign)

### Plugins & content delivery

- **Start here:** [Plugins](Plugins) — node repos from git, no NuGet
- [Plugin Manual](PluginAuthoring) — author · publish · install · own registry
- [Plugin Registry](PluginRegistry) — memex re-serves plugins over REST
- [Plugin Source Credentials](PluginSourceCredentials) — a git source names its own token (vault, by reference) or another App installation; a declared credential that is missing refuses by name
- [The Plugin Registry Index's Per-Request Cost](PluginRegistryIndexCost) — the authenticated bundle index evaluates entitlement per package and queries the mesh per request (12–19 s to first byte for 8.7 KB), and that one cost reads as two unrelated incidents because it meets a 10 s auth budget and an unbounded assembly stage; why widening a client budget moved the symptom instead of fixing it
- [Webhook Inbox](WebhookInbox) — external services deliver into {target}/_Inbox
- [Plugin Packaging](PluginPackaging) — bundles, the framework identity, and the `Release` node that links a release to its assemblies per architecture
- [Install Readability](InstallReadability) — the two doors an install can open, and the cover-grant deadlock detector
- [A Module's Static Web Assets](ModuleStaticAssets) — a module's CSS/JS ride the bundle in their own folder and must land MODULE-RELATIVE beside the entry assembly; anything that copies only the closure loads perfectly and 404s every asset behind one Debug line
- [Static Repo Import](StaticRepoImport)
- [Module Sync Per Manifest Hash](ModuleSyncPerManifestHash) — an instance always syncs every module it has: each module is judged alone by the content hash in its manifest.lock (unchanged writes nothing, changed syncs, a declared platform floor above the running platform declines that one module), and the seal decides only adoption versus compile — never whether sources arrive
- [Sources Sync on Push](SourcesSyncOnPush) — a GitSync'd Space takes its sources on every push to the configured branch, at the pushed commit, never waiting for a green build; a periodic branch reconcile repairs a lost webhook; an import prunes only nodes the repository put there, never runtime state
- [Source Retirement](SourceRetirement) — when the repository deletes the whole folder a GitSync'd Space mirrors (a package renamed or removed), the sync retires the nodes that folder imported instead of refusing forever; how a deletion is told apart from a mistyped subdirectory, and what goes and what stays
- [Declared, Not Derived](DeclaredNotDerived) — what the platform cannot run without (models, providers, agents, queues, policies, credential references) is declared in config or committed content; a boot-time importer never deletes a declared item because a module did not contribute it on this replica, and pruning removes only what the declaration dropped
- [Adopt Then Sync, Per NodeType](AdoptThenSyncPerNodeType) — the seal is a REPOSITORY fact and adoption is a per-NodeType one, so landing a Space on the sealed commit is not enough: an adopted type's sources wait for the bundle built from them, the rest of the Space imports, and a partially-held Space keeps the commit it genuinely holds
- [The Sync-Ref Contract](SyncRefContract) — an import of a repository whose bundles this instance runs lands on the commit they were baked from, whoever asked — a person's Update included since 2026-09-17; every other repository reads a commit CI proved, or a branch tip a person asked for; resolving the ref twice put sources no build had compiled onto two production portals for five hours
- [Node Type Compilation](NodeTypeCompilation)
- [The Platform Image's Closure](PlatformImageClosure) — the image IS the reference set every satellite's modules compile against; the two invariants, and why every consumer used to discover them by failing to compile
- [Compiled Against A Platform The Instance Does Not Run](CompiledAgainstAnotherPlatform) — the link gate measures a module's bytes against the platform ACTUALLY RUNNING; the source lane measures Code nodes against the platform it is about to ship, and `judge-against-baseline` — the arm that reads what the fleet runs today — is wired into core's promote, not into the satellite PR where the content half lands first
- [Sealed Publication Reads](SealedPublicationReads) — a publication is unreadable for ~90s per target per publish and the `plugins` prefix has two writers; the three answers (404/503/412), the generation that pins one instance, and the mix no reader can detect
- [Sealed Publication Generations](SealedPublicationGenerations) — the layout that makes that mix UNREPRESENTABLE (a directory per publication plus a pointer swapped last), the reader contract, the retention rule, and the ordered migration that avoids a new-writer/old-writer half-state
- [The Publication Names Its Platform](PublicationNamesItsPlatform) — a sealed publication records the platform set it was baked on (`platform-set.json`) and a satellite gate composes its host on exactly that set, so host and seed are one set identity and a reseal mid-run cannot decline every bundle
- [Install Completeness](InstallCompleteness) — what an install RECORD declares landed, compared against what is actually in the mesh; the comparison nothing made until #3485, and why only one of its five verdicts is a pass
- [Declared Is Not Landed](DeclaredIsNotLanded) — the three exits an install can take and the one that never looked at the mesh: an UPDATE fetched the manifest diff alone, so a node lost after a previous install survived every subsequent update, each reporting success. The measured case, the batched presence read that fixes it, and the sweep hazard that made the damage read smaller than it was
- [One Partition, One Bookkeeping](OnePartitionOneBookkeeping) — a partition written by BOTH a GitSync source and the registry installer keeps two independent records of one mesh; the seal reconcile rewrites the content and the next registry delta is computed against a record that stopped describing it, so `Store` on memex became a mix of 1.10.3 and 1.11.1 and `Store/Catalog` parked on `CS1061`. The invariant, why resetting the record or diffing the mesh both produce a ping-pong, and the two gates
- [Sync Source Follows Publication](SyncSourceFollowsPublication) — a package that moved repositories leaves its `_GitSync` naming the old one; the unattended update lane re-points it to the repository the registry publishes it from, as System, unless the registry also lists the old one or nothing shows it was the package's former home.
- [CI Content Bake](CiContentBake)
- [The In-Mesh Warning Standard](InMeshWarningStandard) — in-mesh C# is the only C# no `-warnaserror` build ever sees, and the bake was discarding its warnings too; the two shrink-only ratchets (real warnings, and CS1591 on its own), why the RUNTIME compile must stay lenient — a parked NodeType refuses readiness and stalls a rollout — the three codes the platform itself was emitting into content it does not own (850 raw occurrences → 375), and the observe-only default that lets a repo adopt without going red
- [A Gate Must Compile the Same Program](AGateMustCompileTheSameProgram) — the pre-push NodeType gate compiled each source file on its own while the mesh concatenates them into one unit, so a nullable-context directive in the first file (in force in the last) reached nothing and the gate was blind to diagnostics the bake then filed under the NodeType's name with no file and no line; what the unit boundary decides, the culture-sensitive `StartsWith` that a naive reproduction gets wrong, and the parity test that caught it
- [Bundle Delivery Stages](BundleDeliveryStages) — the four independent stages between a merge and a portal serving prebuilt bytes (write · compose · select · deliver), which of #3461 / #3732 / #3768 / #3583 owns each, the instrument that answers for each — and why a reading taken at one stage is not evidence about another
- [Framework Identity Churn](FrameworkIdentityChurn) — the identity moves on every core COMMIT, not on every content change (43 merges, 5 touching the full-MVID set, ≥18 identities in 24h); the commit sha compiled into `AssemblyInformationalVersion` is why, the falsification test that refuted the local fix (0 of 22 control, 22 of 22 and 21 of 21), and the four costed options with every runner-hour labelled as arithmetic
- [Prebuilt Bundle Retention](PrebuiltBundleRetention) — the sweep that prunes what CI bakes: where it is registered (and why "zero callers" was measured twice and wrong both times), the deletion default that is `true` in code and `false` in the chart, the report that names its denominator, and the pinned satellite gate the protected set cannot see
- [Storage Prune](StoragePrune) — the standing, control-run measurement of the volumes that hold built artifacts: the classes every bundle byte falls into, the two kinds of garbage the operator command may delete itself, and why the prebuilt-bundle store could not be pruned on 2026-10-19
- [Shared Artifact Store](SharedArtifactStore) — one control-owned store per environment for bundles, modules and caches: the build server the only producer, portals read-only, one-way sync to a client environment's control, local modules built by each control, one sweep
- [Deploying a plugin change — merging is not shipping](DeployingPluginChanges)
- [Module Activation Head Ownership](ModuleActivationHeadOwnership) — which generation a deployment runs is a decision every replica writes to ONE shared file and replaces unconditionally; why the same-content case is already benign, why the regression propagates into the proposed module set rather than being bounded by it, why routing the write to an owning hub is a cycle (boot reads the record before the mesh exists), and what deriving the head costs measured rather than estimated
- [Module Adoption Policy](ModuleAdoptionPolicy)
- [Publishing A File On A Shared Volume](AtomicFilePublication) — a name readers watch must appear holding the whole file or not appear at all, and `File.Move(…, overwrite: false)` does not promise that: on a volume without hard links (Azure Files) its failed rename COPIES into the final name, which is then incomplete and exclusively locked for the length of the copy (measured: 21,573 sharing violations, 52,619 incomplete reads, ZERO "absent"). The primitive that replaces it, what it refuses rather than copies, and what is still not atomic
- [Module Build Architecture](ModuleBuildArchitecture)
- [Module Closure Accounting](ModuleClosureAccounting)
- [The Module Identity Anchor](ModuleIdentityAnchor)
- [Two Identity Schemes, One Comparison](ModuleIdentitySchemes) — a bundle states a `g<sha>` commit identity and a portal resolves an `s<hash>` surface identity, so the #4161 discriminator answered "different" for every pair in the fleet: measured on the control instance, eight modules declined on every boot and reported as "a restart activates them" across a restart that could not clear one of them
- [Module-Owned Siblings Ride](ModuleOwnedSiblingsRide)
- [The Module Platform Link Gate](ModulePlatformLinkGate)
- [The Platform Compatibility Ladder](PlatformCompatibilityLadder) — platform builds are backwards compatible within a major and a compatibility epoch, so plugin bytes built on N run unchanged on N+1; the floor/ceiling/epoch that bound it, the machine-checked break declaration, the API-break catalogue (static verdict vs what really happens at run time), the check that blocks every platform pull request on the deployed plugin set, and what no surface check can see
- [The Module Update Ladder — Rule Table](ModuleUpdateLadder) — the ladder written as rows a test can check (platform fixed while a module moves, platform rolls under unchanged modules, store copy against image copy, prebuilt adoption, seals, source sync, the control instance, the 2026-10-05 incident), each row tied to its policy, the code that decides it and the test that holds it, plus the ordered P/M matrix every instance is walked through
- [Rolling-Update Build Tolerance](RollingUpdateBuildTolerance) — why a rolling platform update recompiled Store/Plugin ten times in four minutes and blanked every instance behind "build did not settle within 30s" (two generations, one record, one framework identity per record), and the rules that let an instance render on the last build its process can load instead
- [The Module Publication Gate](ModulePublicationGate) — a bundle used to reach the live registry from inside its own pack leg, before the sibling suites, the portal-host shards, the compile-check and the Tests-area gate had reported; the hand-over moved downstream of the full source verdict, and what it refuses (failed, skipped, cancelled, missing, foreign-lane, substituted)
- [Live Module Update](LiveModuleUpdate) — a module update goes live in the running process by default: every module in its own collectible load context, the old generation swapped out and unloaded; a restart only when a module declares `restartRequired` or the live swap fails (policy `module-live-update-default`)
- [Boot Progress](BootProgress) — what a person sees while a fresh portal boots: ONE progress document recorded by the code doing the work, served at `/_boot/progress` and rendered by the boot page and the memex-local terminal; and the module phase landing in parallel by dependency level, with each module-only bundle downloaded once
- [Module Generation Substitution](ModuleGenerationSubstitution) — `Assembly.LoadFrom` does not promise to load the path it is handed: a byte-identical copy the load context already holds is returned instead, silently, so the loader recorded the generation it ASKED for while the process ran another; the three answers that replace two
- [Module Set Convergence](ModuleSetConvergence)
- [Module Versioning](ModuleVersioning)
- [Modules](Modules)
- [Required Module Authority](RequiredModuleAuthority) — `Modules:Required` is an array and configuration merges arrays BY INDEX, so a record's list is an overlay and not a statement: a shorter list leaves the image's tail required and an EMPTY list requires MORE; the scalar claim that lets a record say "these and only these", why it is opt-in, and the two instruments that make the gap visible
- [Package Mark Inheritance](PackageMarkInheritance)
- [Pin-Boundary Contracts](PinBoundaryContracts)
- [Platform and content — two layers, two cadences](PlatformAndContent)
- [Platform Build Identity](PlatformBuildIdentity)
- [The Platform-Shipped Witness](PlatformShippedWitness)
- [The Plugin Build Contract](PluginBuildContract)
- [Plugin Bundles in the Registry](PluginBundlesInTheRegistry)
- [The Registry Listing Cache](RegistryListingCache) — GET /api/plugins re-read the whole repository per request and blew its 30 s budget ~60×/day; what is cached is the SOURCE snapshot, never the response, which is what keeps the fix from becoming a disclosure — and the read itself now transfers only the manifests it parses (47.8 MB / 13 s becomes 1.3 MB / 3.3 s) instead of the whole repository
- [The Bundle Transfer Budget](BundleTransferBudget) — a module adopt's 120 s attempt used to cover the whole archive download, so the budget measured size ÷ throughput instead of whether the registry was answering; 18 adopts failed at exactly the outer 3-minute bound recording neither bytes nor elapsed time, which is why they could not be explained
- [Plugin Publication Provenance](PluginPublicationProvenance) — the signed publication callback names the CONTENT commit that was built and the platform version read from the selected portal image, never the calling workflow's commit or event; core CD building Plugins used to announce a core sha as a Plugins commit
- [Plugin Update on Green Build](PluginUpdateOnGreenBuild)
- [The Plugin Registry Serves Each Line](PluginRegistryServesEachLine) — a registry source declares its ref per platform line (`lineRefs`), every consumer states its line, so a v3 instance is listed and served `main3` and a v4 instance `main`

### Reliability & wedges

- **Start here:** [Error Propagation & Wedges](ErrorPropagationAndWedges) — drive wedges to 0
- [Fault Classification](FaultClassification) — one classifier answers why work ended in an exception (cooperative cancel, timeout, scope or hub teardown, a transient fault of the transport, store or network, or a real fault); every older predicate is a forwarder onto it
- [Which Kind of Silence](WhichKindOfSilence) — a quiet log has four causes with four owners; the liveness heartbeat that separates them, and the CPU sample and page snapshot that agreed with the wrong one
- [Action-Block Wedge Prevention](ActionBlockWedgePrevention)
- [Riding Out a ShuttingDown Address](RidingOutAShuttingDownAddress) — the one transient NACK, and the two axes a ride-out must bound separately
- [Hub Initialization Failure](HubInitializationFailure)
- [Orleans Stream Pub-Sub Durability](OrleansStreamPubSubDurability) — a publish with no subscriber succeeds, so a cross-silo reply can vanish with nothing logged
- [Durable Streams Are Mesh Nodes](DurableStreamsViaMeshNodes) — the design that retires the memory stream without a provider
- [Durable Streams](DurableStreams) — a stream of saved mesh nodes consumed inside a hub: ordered appends, a lease that is the subscription, an acknowledged checkpoint, takeover, orphan and wake
- [The Pod-Hub Claim Must Be Re-Asserted](PodHubClaimReassertion) — a claim asserted once into a directory that is re-partitioned on every membership change is lost silently, and forever
- [Oversized Delivery Refusal](OversizedDeliveryRefusal) — a message too large for its transport destroys the connection carrying it; refuse at the producer, never raise the limit
- [Content Sync Visibility](ContentSyncVisibility) — a Space whose assets the transport refuses says so, on the Space itself, naming the file, its size and the limit
- [Out-of-Band Content Transfer](OutOfBandContentTransfer) — a content file too large for one delivery travels through the content store behind a content-addressed handle, never on the message
- [An Unreachable Store Is Not a Refusal](StoreUnreachableIsNotARefusal) — one classification, three consumers; reporting an availability failure as a verdict is how a retried create becomes a duplicate
- [A Name That Does Not Resolve Is Not Transient](ANameThatDoesNotResolveIsNotTransient) — the default pipeline retried a hostname that does not exist three times and logged each attempt at Error, so a URL in somebody's data manufactured a platform incident; the one socket error that is permanent, why the breaker must not count it either, and the control that keeps a nameserver hiccup retryable
- [Every HttpClient Names Its Pipeline](EveryHttpClientNamesItsPipeline) — `Source: '-standard//…'` was the shared defaults pipeline every non-re-registered client rode under one empty instance and one circuit breaker, not an unnamed client; the pipeline instance is now the client's own name, and the timeouts behind it were the self-update hand-over meeting a restarting control instance
- [A Departed Silo Is Not a Delivery Defect](ADepartedSiloIsNotADeliveryDefect) — two incidents (191 and 3,959 occurrences) read as two defects for four weeks and are ONE root; which predicate sees which of the four rejection shapes, why the cure is the classifier and never a retry, and why an incident fingerprinted on a dependency's logger counts attempts rather than verdicts
- [A Timed-Out Delivery Is Still Held by the Callee](ATimedOutDeliveryIsStillHeldByTheCallee) — a response timeout is a caller-side give-up timer, so the six-retry ladder sized for an instant rejection re-sent seven copies of every slow delivery and held a dispatch slot for 3 m 40 s; the three-predicate ladder that separates "is this transient" from "may we send it again", and the one caller that keeps the wider answer because it is idempotent
- [The Subsystem in the Title Is Not the Cause](TheSubsystemInTheTitleIsNotTheCause) — six tickets named two Orleans subsystems and grouping them on that was wrong three times; the three questions to ask per ticket, the pod-hub address suffix that is a process id rather than an operation id (which moved one investigation to the other side of the call), the two `memory-streams` tickets whose live traffic has different owners, and the precondition for folding a symptom into its root
- [Reading a Routing Saturation Report](ReadingARoutingSaturationReport) — the `[ROUTE]` back-pressure line is a gauge over three different facts, and for most of the tickets it produces the causal arrow runs the other way; which number answers which question, the two opposite pool states that printed the same number because the report showed the one gauge blind to the cause it named, and the oldest-leg age that separates load from a leaked slot in a single sample
- [The Compile-State Satellite Is Retired](CompileStateSatelliteRetired) — a phase-1 dual-write nobody ever read cost one node-operation round trip per NodeType activation and one grain activation per NodeType per state move; measured as the destination of boot-time placement timeouts, stalled activations and routing back-pressure legs after the compile lane moved off the ThreadPool, and removed rather than batched
- [Compiling Off the ThreadPool](CompileOffTheThreadPool) — a NodeType compile held the silo's shared ThreadPool twice over (its async leaf ran Roslyn on a pool worker, and ConcurrentBuild fanned each emit out onto the pool); the probe that measured it, the fix, and the roll-time routing starvation it bears on
- [Blocking Leaves Off the ThreadPool](BlockingLeavesOffTheThreadPool) — every IIoPool's blocking leaves borrowed ThreadPool workers under caps up to 256, and a kernel cell's compile ran on one; what the production stall readings (#5388) say was GC and what was blocking, and the fix
- [A Bulk Create Compensates Per Node](BulkCreateCompensation) — every row is durable before any post-creation handler runs, so one critical failure left the failed node AND every node after it, whose handlers never ran and which nothing can tell apart from a success; what the rollback removes, why it walks backwards, and the measured reason the stop is a fault and not a `Take(1)`
- [Undetermined Is Not No](UndeterminedIsNotNo) — a read that did not answer is a THIRD state; the second door that shared the first door's failure domain, and the rule for what a gate does with "I could not determine"
- [Reading a Silo Eviction](ReadingASiloEviction) — a heartbeat newer than the suspect votes is not proof the silo was healthy; the control arm that tells a correct eviction from a false positive
- [Reading a Silo Stop](ReadingASiloStop) — a departing silo's own `SiloStopTimeline` lines, stage by stage, lined up against peers' 30 s cancellation timeouts: which reading means a stopping silo, a cut process or a starved one, and what is not yet established
- [Dead-Circuit Fan-Out Storm](DeadCircuitFanOutStorm) — a closed tab's owner pushed to the corpse for 46 minutes because the only verdict the eviction acts on could not be said; the release tombstone that says it
- [Bake Seal — NodeOps Saturation](BakeSealNodeOpsSaturation) — the mesh's ONE node-CRUD hub stops draining under a bulk burst, and every consumer then reports its own bound
- [Shared-Chain Observer Churn](SharedChainObserverChurn) — Rx subjects copy their observer array on every subscribe and dispose, so read churn on a widely shared query chain allocated quadratically and starved the ThreadPool; the query multicast and its release signals now subscribe and dispose in constant allocation
- [Live Query Re-query Cost](LiveQueryRequeryCost) — every write re-walked the security fold's permanent live queries, so one write cost more the larger the mesh; a live raw query now ignores a change whose old and new node types it can never return
- [A Vanished Child Is Absent](AVanishedChildIsAbsent) — a child directory deleted while its parent was listed failed the whole file-system listing, and a live re-query then reported every row under the parent removed and never listed the write it was answering
- [A Hub Collection That Leads Back To Itself](HubCollectionCycle) — a hub-backed collection whose answer cycles back asked forever, one nested SelectMany per round, until one terminal signal overflowed the stack; the cycle is now refused by name
- [The /api/content 503](ContentRoute503) — three causes with different fixes, why the third wears the first's signature, and the black-box discriminator that needs no log line
- [Refused Replies During Teardown](RefusedRepliesDuringTeardown) — every failure route answers the SENDER, which for a reply is the responder; the answer the caller is parked on is dropped with nobody told
- [Refusing a Lost User Action](RefusingALostUserAction) — a click whose stream is gone is refused out loud instead of dropped as churn; why "deliver it anyway" is not implementable as stated
- [Input From the Subscriber](InputFromTheSubscriber) — a layout area is rendered once per subscriber, and its stream accepts a click, a blur, a dialog dismissal or an edited value only from the identity it was subscribed under; anything else is refused with an answer
- [Guards and Unknown States](GuardsAndUnknownStates)
- [Mesh Admission](MeshAdmission)
- [The Bake Gate Only Stalls a Roll](TheBakeGateOnlyStallsARoll) — a type that never built was read as a regression, a refused pod could not record the failure, and a restarted pod of the serving image refused itself until nothing served; a regression now needs a working build from another, older image, and an image that has served here never refuses itself
- [Disposed Scopes and Dying Hubs — one symptom, five roots](DisposedScopeAndDyingHubs) — every `ObjectDisposedException` on a disposed service scope looks identical in a log and comes from one of five unrelated roots; the discriminators, which are fixed, and the swept inventory of deferred resolve sites
- [Enumerating from a Survivor](EnumeratingFromASurvivor) — a recycle derived its work THROUGH the hub it was tearing down, so only the synchronous prologue ran while that hub was whole and every asynchronous leg after it resolved from a closed scope; the cascade recycled 0 addresses while reading as its own success. Hoisting the resolve — the correction for this family — does NOT fix it when the service is scoped PER HUB, which is the companion clause to R3
- [A Stale Index Row Confirms Itself](AStaleIndexRowConfirmsItself) — a torn-down partition leaves index rows behind, and the listing that would disprove one is answered by the same index, so absence is unaskable rather than merely unproven; the storage providers are the only independent witness, the answer is worth nothing unless it is asked BEFORE the work, and fail-open is the only safe direction
- [Mesh Lifecycle — Build Up & Tear Down](MeshLifecycle)
- [Address String Form](AddressStringForm) — an address has ONE string form, `host~path`, and it round-trips; `ToString()` rendered `path~host`, so a pod-hub key parsed back reversed with no error
- [Ordered Route Channels — the FIFO Key Is (Destination, Stream)](OrderedRouteChannels) — a stream-routed address is a multiplexer, so keying the router's ordering FIFO on the destination serialised a whole process's data-sync traffic into one lane with one in-flight cross-silo grain call; 62 of 64 dispatch slots queued behind one cache hub for 1.5 h while the peer pod's local lane read as load, and the identity that separates the streams was already stamped on the envelope
- [Pod-Hub Delivery — the Transport Swap and its Roll Plan](PodHubDeliveryRollPlan)
- [Hub Service Layers](HubServiceLayers) — MeshWeaver's own DI container, `MeshServiceProvider`: a hub level holds only its own descriptors and the instances it built; a parent's scoped service resolved in a hub gets the hub's dependencies; module types answered by a registration source; per-instance locks, no process-static cache (replaced Autofac, MeshWeaver#7145)
- [The Portal Heap Is Hubs](PortalHeapIsHubs)
- [Type Registry Layers](TypeRegistryLayers) — a hub's `ITypeRegistry` holds only the types it adds or overrides and resolves the rest through its parent, the same shape as the hub's service layer (MeshWeaver#7167)
- [Per-Process Infrastructure Hubs](PerProcessInfrastructureHubs) — a hub that exists once per process is addressed `portal/{role}-{meshId}`, under a type the router carries to that process; why the activity-tracking hub left `activity/_tracking`
- [SignalR Mesh Participant — joining the mesh over a WebSocket](SignalRMeshParticipant)
- [Teardown Layers — work finishes, nothing is forced](TeardownLayers)
- [Teardown Verdicts Are Causal, Not Timed](TeardownVerdictsAreCausal)

### Testing & debugging

- **Start here:** [Writing Tests](WritingTests)
- [Negative Controls](NegativeControls) — a pin is only a pin if it fails against the defect
- [Timeout == Error](TimeoutIsError) — a product timeout terminal that fires during a test fails it unless the test declares the timeout as its subject; the guard is armed on every core test assembly
- [Fault-Injection Harness](FaultInjectionHarness) — deterministic, releasable faults (silo kill / drain / linger, flush hold, NotFound window, change-feed and first-frame holds, webhook loss) and one isolated regression per production incident, each with its negative control
- [Reactive Test Assertions](ReactiveTestAssertions)
- [Test State Isolation](TestStateIsolation)
- [Test Log Levels — Warning Only](TestLogLevels) — unit and CI test runs write Warning and above to the shared test sinks, with no Information allow-list; how a test captures a lower-level line, and `MW_TEST_LOG_LEVEL` for local reading
- [Disposable-mesh e2e](DisposableMeshE2E)
- [Debugging Message Flow](DebuggingMessageFlow)
- [Debugging Disposal & Leaks](DebuggingDisposalAndLeaks)
- [Departed Platform Assemblies](DepartedPlatformAssemblies) — an assembly that leaves the platform for a module breaks every OTHER module that binds it, at LOAD time and invisibly to every compile gate; why "those are the platform" is one answer per host
- [Detached Response Continuations](DetachedResponseContinuations) — why a `hub.Observe(...)` continuation runs on the RESPONDING hub's action block, what that cost on the mesh's one node-CRUD hub, and the six invariants that make the hop an opt-in rather than the default
- [Reading a Disposal Stall Verdict](DisposalStallVerdicts) — what each field of the disposal snapshot actually measures, the three that were read as evidence while measuring nothing, and the verdict hole that sent 47 reports to children that were not the problem
- [A Failure Report Answers Its Own Instruction](AFailureReportAnswersItsOwnInstruction) — a report that says "find why this hub disposed" while holding the answer, and an outstanding-work field that rendered "not measured" identically to "none"
- [A Fault Does Not State the Verdict](AFaultDoesNotStateTheVerdict) — a fault logged at Error claimed the outcome a later branch decides, so once a recovery path was added every benign blip filed a red line asserting held rollouts; why the watcher's Error-and-Critical capture rule makes that claim the permanent record, and why the issue could never stay closed
- [One Log Site, Many Terminals](OneLogSiteManyTerminals) — an incident fingerprint keys on the message, so it SPLITS one log site across tickets and FOLDS unrelated roots into one; how to group a cluster of timeout tickets on the innermost TERMINAL before fixing any of them, why a count whose log statement precedes the recovery branch establishes neither breakage nor a fix, and the three reasons a frozen `lastSeen` is not the fix working
- [Ambient Test-Host Hangs](AmbientTestHostHangs) — what decides whether a killed test host can be diagnosed at all, and the readings of it already falsified
- [In-Mesh Tests and the Seal](InMeshTestsAndTheSeal) — a Tests area no required context executes is a latent trunk red the seal detonates fleet-wide; how to measure a gate before requiring it
- [Cancel and Join Are Two Questions](CancelAndJoinSequencing) — a deadline that asks work to stop and a deadline that waits for it to have stopped must not share one clock
- [Collection-Scoped Test Fixtures](CollectionScopedTestFixtures)
- [Debugging Native Crashes (core dumps)](DebuggingNativeCrashes)
- [Collectible Thread-Static Handle Reuse (CoreCLR)](CollectibleThreadStaticHandleReuse) — a thread exit frees a slot in a LIVE collectible context's handle table when a thread-static index was reused after an unload; sighting #18's dangling static base, reproduced deterministically
- [Peer Death Is Dated by Its Exception Class](PeerDeathIsDatedByItsExceptionClass) — a frozen silo and a dead silo raise different Orleans exceptions, so the changeover between them timestamps the crash; how one pod's SIGSEGV became three issues, and how to get a dead pod's own account out of Loki
- [Reading the Memory Watchdog](ReadingTheMemoryWatchdog) — a step with no mesh class active is a plain test class, a ramp across mesh classes is retention; the guard states what it measured, never a cause
- [Debugging Postgres in Prod / Test](DebuggingPostgres)
- [Decentralised Tests](DecentralisedTests)
- [Gate Content Assets](GateContentAssets)
- [In-Mesh Build and Test](InMeshBuildAndTest)
- [Orleans Test Routing Pattern](OrleansTestRoutingPattern)
- [Reading CI Signals](ReadingCiSignals)
- [The Canonical Node-Test Harness](CanonicalNodeTestHarness) — `run-node-tests.py` has one home and the satellites launch it; how three vendored copies broke silently and differently the day the compile model changed, and why the one-line revert is measurably not the fix
- [Which Attempt an Artefact Belongs To](ArtifactAttemptAttribution) — a run holds every attempt's artefacts and the API names no attempt; how the required check consolidated attempt 1 over attempt 2's green and could not be re-run to green
- [Workflow Permission Pairing](WorkflowPermissionPairing) — a job-level `permissions:` in a shared lane is a requirement on every caller; an unpaired one is `startup_failure` with zero jobs

### Deployment & ops

- **Start here:** [Deployment](Deployment) (the router)
- [AKS](DeploymentAKS)
- [The Private Network](PrivateNetwork) — one Headscale network between the estate's machines: how laptops, phones and Mac hosts join (sign-in or a one-time key), MagicDNS names, the bridge that publishes a Mac's local portal at a public name, the sign-in gate for non-local hosts, and Mac telemetry over the network
- [Planning a Database Migration](PlanningADatabaseMigration) — the process (policy `db-migration-planned`): expand-only migrations, the `Db-migration:` declaration and its rehearsal, `ExpectedDbVersion` on the release marker, and every roll path migrating first or refusing — with the operator interlock that does not depend on the build being rolled
- [Database Migration Procedure](DatabaseMigrationProcedure) — the schema moves before the image, every roll; the 2026-09-03 wedge behind a 200, the recovery, and why a migration deadlocks under load
- [Container Apps](DeploymentContainerApps)
- [Hybrid delivery — GitHub for code, Azure DevOps for the deploy](HybridGitHubAzureDevOps) — for organisations whose change management lets ONLY an Azure DevOps pipeline touch the cluster: the GitHub App that merges to main is the App that triggers the deploy, one Azure Pipelines run per SEALED image set (never per push), the record selects the executor, and the pipeline ends with one signed report — same record, same action, a different executor
- [In-cluster databases](InClusterDatabases) — each instance's PostgreSQL as its own Helm release: a CloudNativePG Cluster on a dedicated `db` node pool, primary and standby in two zones; why neither the chart's bundled Postgres nor the shared Flexible Server serves a client instance
- [Local Dev Workflow](LocalDevWorkflow)
- [Onboarding a New Environment](OnboardingNewEnvironment)
- [Unclaimed Control-Plane Requests](UnclaimedControlPlaneRequests) — an InstanceAction at version 1 with an empty log means "queued", "nobody is listening" and "the operator died holding it" in the same bytes; the 2026-09-10 measurement, the `Ops/Status` staleness that DOES discriminate, and the acceptance signal that does not exist
- [Release & Self-Update Strategy](ReleaseStrategy)
- [CD Delivery Lines](CdDeliveryLines) — one `main-cd.yml` delivers every branch line (`main`, `main3`): the line is derived from the event and refused by name otherwise, each line runs its own copy of the file, its own Plugins branch, floating label and concurrency lanes, and every "newest set" selection stays inside the line's major (policy `major-lines-run-separately`)
- [Release Channels](ReleaseChannels) — a channel is a named, moving pointer to an immutable release; `latest` is derived and only `stable` is promoted, and a channel names what to SELECT while the selection always resolves to an immutable id that is what gets pinned, recorded and run
- [Canary Per Major Line](CanaryPerMajorLine) — one canary deployment per major line follows `latest` for the platform and every module; every other deployment of the line follows `stable`, which advances only after the canary soaked a build green, computed once on the control instance and taken by followers as one wave
- [Release Editions and the Declared Labels](ReleaseEditions) — every moving image label (`3-latest`, `3.1-stable`, `3-mac`, `3-enterprise`, `main`) declared in one file that retention excludes by name; who writes each one, and the gap to close before a Mac Studio or Mac mini can host an instance
- [Release Support Policy](/Doc/Architecture/SupportPolicy)
- [Released Artifact Retention](ReleasedArtifactRetention) — retain artifacts for at least 30 days, supported releases for their support lifetime, and every artifact still needed by a published set or consumer
- [Platform Versioning (SemVer)](PlatformVersioning) — continuous builds move from `3.0.0-ci.<run>` to plain `3.<minor>.<run>`, where the patch is the same CD run number, so both notations share one lineage; `3-latest` is a seed pointer and never a record value; the inventory of every producer and parser across core, Plugins and Memex; and the readers → records → minter migration order
- [Platform 4 on .NET 11](Platform4Net11) — the declared break that moves the platform to `net11.0` and line 4.0: what changed in core, the dependency order the fleet lands in, and the control-first move of instances from `updatePattern: "3.*"` to `"4.*"`.
- [Major Lines Run Separately](MajorLinesRunSeparately) — a new major launches as its own line: `main` for v4, `main3` for v3, each with its own build-server channel (`latest4`, `latest3`), images, SDK and resolution, so a major bump never reaches a dependent on the previous one.
- [Self-Update Target Selection](SelfUpdateTargetSelection) — candidates are ranked by the CD run number, not the version string; a mislabelled line outranked every sealed set for ever, and an install on a withdrawn tag could never see anything newer
- [The Self-Update Registry Credential](SelfUpdateRegistryCredential) — which plugin-registry key may be presented to a container registry: a DECLARED pairing, never host equality or name resemblance; an absent declaration refuses
- [Retired Package Convergence](RetiredPackageConvergence) — a package the plugin repository retired is DECLARED in the registry listing (never inferred from absence): the compile watcher skips its types quietly (one Information per boot, no Error park) and its install record is removed through phase 1 of the one uninstall request, data retained
- [Package Supersession](PackageSupersession) — a renamed or merged package DECLARES `supersedes: [old ids]`; every instance that installs it retires the old packages through the one uninstall request — module, hubs, install record and partition, an orphan without an install record included — refused by name on user data or a dependent
- [Package Uninstall](PackageUninstall) — one request in two phases: retire the module, close the hubs, remove the install record, block re-install and preview what would be destroyed; drop the partition storage and its registry record only on the requester's exact confirmation; refuse a shared partition or one holding user data
- [Module Reload](ModuleReload) — one request, "reload module M on this instance": resolve the newest compatible published version by its declared floor (never a seal), land it, activate it live or with exactly one automatic restart, and report on the request node what was found, what landed, how it activated and what every replica loaded
- [Instance Reboot](InstanceReboot) — one operation, "reboot this instance": sync every module source, land every module's newest compatible version, pick the newest admitted image, ONE roll or restart, verify every booted process (health plus a thread-start smoke check); a person's call is the signature, and the instance's own watchdog may trigger it on an explicit wedge predicate, rate-limited and alarmed
- [Self-Update on the Control Lane](SelfUpdateControlLane) — detection stays on the instance, the apply is one signed event to the control instance, the chart's one declaration binds the self-patch Role to the poller's intent; no portal holds a credential that changes the cluster
- [Self-Update Announcement Key](SelfUpdateAnnouncementKey) — a deployment that must not hold the fleet inbox secret announces its own self-update with a key of its own; the key causes nothing but that record's self-update events, and a record that declares one is no longer announceable with the fleet secret. The deployment's administrator generates it under /Admin/Settings/ControlLane, and the control instance registers it
- [Instance Secrets](InstanceSecrets) — secrets a global administrator enters in the portal: stored encrypted in the instance's own mesh, used live with no restart, never read back; the write-only secret control, the fingerprint rule, and the slots that limit which settings the portal may set
- [Instance Repository Access](InstanceRepositoryAccess) — the boundary rule (the control instance knows an instance's basic configuration and nothing more), package sources an instance's administrators keep on the instance, and the instance-owned GitHub App created through GitHub's manifest flow
- [Control Lane](ControlLane) — the signed control→instance lane: the control instance runs an approved Recycle or DeleteSpace INSIDE another instance's mesh; the target verifies signature, expiry and single use, computes its own plan, refuses any plan the approval did not bind, and reports every step back signed
- [The Continuous Delivery Contract](ContinuousDeliveryContract) — all-or-nothing publication; verify the image, never the tick
- [Set Numbers Follow Commit Order](SetNumbersFollowCommitOrder) — a higher platform-set number never carries older code: who reads the number, what an inversion costs, and why an overtaken delivery run takes a new number
- [Why the Fleet Stopped Rolling Itself](SelfUpdateFreeze) — the September 2026 measurement: a frozen `heldReason` is history, not a hold; a policy record that lost its own policy; "waiting for an approval" is not a freeze; and the seal that a cross-repo pair skipped
- [Reading a Bake Publication Receipt](BakePublicationReceipt) — the four target outcomes and what each licenses; the one that had no word rendered "already everywhere" as "reached nothing", and two readers acted on it
- [CD Reconciles the Plugins Seal](CdReconcilesThePluginsSeal) — a set seals on its trio alone, so it can seal with no `plugins` publication for its framework identity; why the reconciler REPAIRS that rather than the seal forbidding it, and the three probe answers of which only one licenses a re-attempt
- [The Self-Update Schema Wall](SelfUpdateSchemaWall) — every schema-bumping release is un-takeable by self-update, the stall is invisible, and a promoted tag is not a deployable tag
- [Bake Identity Mismatch](BakeIdentityMismatch) — why a green CD can publish a bake no portal adopts, and the one rule that keeps two images of one commit on one address
- [A Set That Contradicts Itself](SelfContradictingSet) — two CD runs of one pair left a 9985 tester and floor next to a 9984 portal; the gates that keep a set's halves on one build
- [Release Availability Gates](ReleaseGates) — one predicate for package availability; on a platform roll its refusals are advisories (the platform rolls independently of packages), never a hold
- [Deploying Across Platform Versions](DeployingAcrossPlatformVersions) — the ladder: platform and plugins roll separately; a seal gates a roll only behind a declared break
- [Adopting .NET 11](AdoptingDotNet11) — what .NET 11 / C# 15 offers the v4 line, checked against the official pages: where unions, Runtime Async, zstd, circuit pause and native OpenTelemetry apply here, what our policies forbid, the verification each needs, the order, and every .NET 11 breaking change that touches our code; plus what was measured on v4 before adopting anything (the thread-pool census fix, the runtime compiler still on C# 14, ZIP CRC32 refusals, net10 vs net11 hot-path benchmarks, and the Runtime Async decision)
- [Adding a Data Sync Needs a Global Admin](DataSyncApproval) — a sync is a standing grant, not a one-off action: it keeps moving data indefinitely under an identity nobody re-examines, so the review at creation is the only one there will be. The trigger list, what is explicitly NOT covered, why a credential request instead of a proposal is the anti-pattern, and the one finding that blocks rather than being filed
- [Policy Not Prose](PolicyNotProse) — never hard-code a decision's date or author into source, a comment, an XML doc comment or doc prose; a policy is a record with a value and an in-force date and everything else cites its id. The register, what counts as evidence rather than a policy marker (and so stays), the review finding, and why it is forward-only with no backward migration
- [Issue Taxonomy and the Release Readiness Gate](IssueTaxonomy) — four axes on every issue, and the one that is a gate: `sev:B` and `sev:H` must both be zero to cut a release; why only bugs carry a severity, why a zero is only trustworthy when its query's coverage is, and why the ledger stays in GitHub rather than being mirrored
- [Combo Gate Wiring](ComboGateWiring) — the roll consults the combo verdict; a Red is a package advisory and the roll proceeds, and "could not find out" is neither clearance nor advisory
- [Roll Selection](RollSelection) — selects the newest admitted platform release; incomplete package coverage and an empty package denominator are package advisories on it, never a reason to skip; and never roll backwards
- [Release Process](ReleaseProcess)
- [NuGet Package Retirement](NuGetPackageRetirement) — two packages survive (the Aspire integration and the `dotnet new` template) and the other forty-three are unlisted; what unlisting does and does not break, the derived retirement sweep, and the ground rule that startup dependencies become Aspire options rather than new packages
- [Repository Dependency Direction](RepositoryDependencyDirection) — the platform never depends on a plugin repo; the inventory of every edge that still does
- [The Cross-Repo Pair Gate](CrossRepoPairGate) — a removal here reds a plugin repo's trunk hours later; the deleting half lands LAST; and the REQUIRED dependent-suites verdict runs the Plugins suites a diff can reach against the candidate (a measured break merges only when declared)
- [One Promotion Gate](OnePromotionGate) — a core merge waits on no other repository (policy `dependents-verify-on-their-side`); always build the newest green core with the newest Plugins, and arm the fleet on the platform verdict (the arming mechanics: cursor, completion marker, resume, base)
- [Platform and Module Deploy](PlatformAndModuleDeploy) — two separate deliveries: every platform build goes to control first and the fleet only after control runs it; modules publish and auto-update on their own lanes; the alarm that keeps control on the latest build; what was measured and removed
- [Paired Change Sets](PairedChangeSets) — pair a core and a Plugins pull request so the two are built and tested together before either merges
- [Platform Script Resolution](PlatformScriptResolution) — a repo runs the platform's gate scripts, never a copy; the local runner must resolve the ref the LANE resolves, which is per-script, so a loader copied from another repo refuses on every call (one repo demands one lane sha, another pins four and the pin gate calls that consistent)
- [The CI REST Budget](CiRestBudget) — every REST call a satellite's CI makes with `github.token` spends one per-repository budget (1,000/hour); the lanes' per-file script fetches were the largest consumer, so they read core over git now, the stage-advance listener stopped answering every reply twice, and each job prints the budget it has left
- [The Shared GitHub REST Client](SharedGitHubRestClient) — the CI scripts read GitHub through one module, `ghrest.py`, which keeps the bearer token on GitHub's origin when an artifact or log read redirects to signed storage (stock urllib forwards it, measured); which scripts carried the leaking shape, why `resolve-platform.py` keeps its own client, and how a one-file-at-a-time lane carries the module along
- [A Stale Run Listing Is Not a Broken Main](StaleRunListingRefusals) — GitHub serves the platform resolver a weeks-old page of workflow runs, per call and with no error (three measured); why only one of the two listings can be checked, why neither retries, and the refusal wording that sent two readers at a `main` that was fine
- [Keeping the Platform Source Pin Current](PlatformRefBumpLane) — a satellite pins WHICH core commit its `src/` compiles against, the image set had a mover and the source ref had none, and a bump PR opened with `GITHUB_TOKEN` is a PR no CI ever runs
- [Transitional Allow Entries](TransitionalAllowEntries) — an allow entry is written for ONE merge and expires with it by mechanism; the instruction that was ignored once cost every C#-touching PR in the fleet ~40 minutes of red
- [Closing Keywords and Issue State](ClosingKeywordsAndIssueState) — GitHub binds a closing keyword to the one reference after it and reads nothing else, so "Does not close #N" closes #N; the three misfires of one day (a disclaimer, a partial claim, and a docs PR narrating the first two), why a severity label may not be closed by a merge at all, the three-check gate, the per-issue escape that keeps it from being a wall, and the four blind spots it keeps
- [Pre-PR Preflight](PrePrPreflight) — one command before opening or pushing a pull request: every body-declaration gate, the source-guard root scan and the Plugins platform-mount checks run locally with the CI gate scripts (offline: what needs GitHub is SKIPPED, never passed); an edited body still needs a manual re-run of the failed body-gate jobs, and the design notes for automating it
- [Pinned Image Retention](PinnedImageRetention) — registry retention deletes what CI pins, and republishing frequency is what destroys a pin rather than what protects it; the guard that names a dead pin, and the retention design that stops the deletion
- [Artifact Retention Interlock](ArtifactRetentionInterlock) — the one mechanism behind the four retention issues: cleanup may delete only what a COMPLETE and FRESH consumer inventory shows to be unreferenced. Three axes (the third asks each installation what it is RUNNING, because a committed pin is a proxy that drifts), the denominator every run must state, the TAG lock a manifest lock does not provide, and the instrument control that replaced an assertion about the fleet
- [CI Artifact Storage](CiArtifactStorage) — where CI's big build outputs live: the measured $260/month GitHub Actions storage bill and the org budget that decides whether a private repo can upload at all, the ONE artifact family that is read across runs (and why most of its bytes are duplicates of themselves), the 66.8 GB uploaded for a reader that was never built — and the stale checkout that made "nothing reads this" wrong, why an EXPIRED artifact is still billed and still deletable, the object-store seam and the degrade rule that keeps the public repo working, and the grants and the one variable the migration still needs
- [PR Artifacts on Our Infrastructure](OwnPrArtifacts) — moving PR compute to our runners did not move its artifact BYTES: the named-artifact transport (`store:` on the shared upload/download actions, a declared store that cannot be used being an error and never a quiet fall back to GitHub), the partial-rerun selection rule, and the four rollout gates that separate "the transport exists" from "a private PR uses it" — including why queue admission is not a native build worker
- [Fleet Registry Retention](FleetRegistryRetention) — the same question asked of `cr.meshweaver.cloud`, the fleet's OWN registry and the default for new instances: what deletes today (nothing — enumerated, with the one row that is a maintainer read), and why a registry with NO LOCK needs a stricter rule than the ACR rather than the same one, because there the derivation IS the whole safety margin
- [An Image's Closure, as Mesh Data](ImageClosureAsMeshData) — what is in `/app`, per platform and per file, as an `ImageClosure` node the CD build writes for every image it publishes (keyed by digest), and the coverage statement a gate prints when it reads one: an absent record is NOT MEASURED, never clean
- [The Image Tag Contract](ImageTagContract) — which image tags the promotion actually publishes, why the portal has no `latest`, and the two-writer history of the one that had no producer at all: retired lane, then retention, and every check green throughout
- [Pin Set Consistency](PinSetConsistency) — every pinned digest EXISTING is not every pinned digest naming the same BUILD; the invariants that red a half-moved set, three written deliberately weaker than the obvious version, and the falsification that found the vacuity trap inside the gate itself
- [The Workflow Expression Limit](WorkflowExpressionLimit) — a workflow string holding a `${{ }}` compiles into one expression that GitHub caps at 21,000 characters; past it the whole workflow is refused at load with no job, and a shared lane takes every caller down. Pass values through `env:`, never as an expression inside `run:`
- [Duplicate Keys in Workflow YAML](WorkflowDuplicateKeys) — a duplicate mapping key is accepted silently and the LAST one wins, so a pin can move in the diff and not in the job; the near-miss, why every existing gate was blind, and the guard that names the file, the key and both lines at the first job
- [Two Files, One Node Path](NodePathCollisions) — the importers derive a node's path from the file's location, so `Foo.md` + `Foo.json` (or `A.md` + `A/index.json`) is ONE node and the import keeps whichever it wrote last; the rule the validate lane's guard mirrors, and the one pair the file-system adapter merges on purpose
- [Image Pair Skew](ImagePairSkew) — a promoted image pairs a core commit with a Plugins head resolved hours later; each half green, the pair never run (the 2026-09-03 sign-in outage)
- [The CD Ledger Records a Failure, Not a Cadence](CdLedgerRecordsFailures) — 109 of 109 `incomplete image set` alarms recorded a delivery that had not failed: the pair tag that cannot be satisfied because Plugins merges faster than a publish takes, the minutes before a publisher even exists, the registry fingerprint that separates an attempt from an absence — and the rebuild-cadence decision this deliberately leaves open
- [The Merge Queue](MergeQueue) — OFF on core `main`; its design, and a steward that re-queues an ejected PR on evidence and never re-runs
- [Review Findings Answered](ReviewFindingsAnswered) — a pull request reads red until the automatic review has landed and each thread it opened has a person's reply; the reviewer's two logins, the quota refusal posted as a review, and the maintainer-only waiver
- [Staged Pull Request Pipeline](StagedPullRequestPipeline) — the expensive suites on a fresh merge with the current main beside the review, then arming only when the review is answered and every required check is green (policy `suites-parallel-with-review`): event-driven advance, three loud releases, and the measurements
- [Fresh Merge Under Test](FreshMergeUnderTest) — every suite job tests the head merged onto the base's CURRENT tip, computed in the job and reported, never the push-time `refs/pull/N/merge` (policy `suites-test-fresh-merge`)
- [Core Test Selection](CoreTestSelection) — which .NET test projects a core pull request owes: the ProjectReference closure, and for `.github/**` a split derived from the tree (lane-consumed → all, read by a test → that test, otherwise none — the shell jobs cover it); unknown fails safe
- [Core Test Shard Weights](CoreTestShardWeights) — how the eight core test shards are balanced: a weight table generated from measured runs (per part for split projects), an every-PR check that each test project runs on exactly one shard, and a weekly drift check
- [CI's Own Shell Scope](CiOwnShellScope) — core's CI-shell self-tests run beside the build and only when their inputs change: a recorded scope decision (an inert-paths allow-list that fails safe), whole-tree guards never path-selected, and a required check that accepts a skip only beside that decision
- [Carving Projects Out Of Core](CarvingProjectsOutOfCore) — what a SOURCE move costs and what it does not
- [Core Carries No GUI Technology](CoreCarriesNoGuiTechnology) — no Blazor, Razor, FluentUI, Radzen, Monaco wrapper or browser automation in the platform repository; the GUI pins and Playwright suites live in MeshWeaver.Plugins, and the proposal for the build tooling that still names a GUI
- [Red-Log Watching & Ticketing](LogWatchTriage) — every `fail:`/`crit:` becomes exactly one triaged issue
- [Sensitive Content Stays Out of Logs](SensitiveContentInLogs) — `[SensitiveData]` marks a content property, and ONE redaction point replaces its value on every log and egress rendering (never in the store); a log line names a message and never carries its body (`Messaging:LogMessageBodies`, off by default), and every egress of node content has a deployment key that turns it off (`GitSync:Export:Enabled`, `GitSync:AllowedPartitions`)
- [Log Entries Are a Query Result, Not a Feed](LogEntriesAreAQueryResult) — `Hosting/LogEntry` is the output of one `Logs` action, so an absence in it is evidence of nothing; the denominator printed on every row, the level that lives on a different node, and how to ask for a line that carries an answer
- [Telling a Stalled Pipeline From a Dead One](TellingAStalledPipelineFromADeadOne) — the incident store carries three clocks and `lastModified` is triage bookkeeping, not ingestion; which query reaches detection and which reaches delivery (and the three that error), the normal-lag-then-silence signature that means dead rather than behind, and why a missing pipeline self-finding is evidence of death rather than health
- [Verifying Chart Values](VerifyingChartValues) — a key can be set, reach the render, and still not be read; why the obvious gate was vacuous for the one component it existed to guard, and the binary check that closes it (the drain that erased every namespace's log history)
- [Measuring a Live Portal Read-Only](MeasuringALivePortalReadOnly) — `/health` first (public, past RLS, a different replica each call), the incident store, the four break-glass instruments, and why an absence needs a coverage fact before it counts as evidence
- [Chart Ownership and the Runner Pool](ChartOwnershipAndRunnerPool) — why the chart's gate is here, what a relocation must carry, and why path-filtering it is unsafe
- [Sharding the Node-Repo Gate](NodeRepoGateSharding) — a cap cut reports as `cancelled`, so the fan-out that removes it, and the fold that keeps ONE required context and ONE gate log
- [NodeType Compile Cache](NodeTypeCompileCache) — the gate reuses NodeType compiles across runs, keyed on each compile's inputs and the PUBLIC SURFACE of every reference, so a module rebuilt with a new identity no longer recompiles every type
- [Applying Is Not Rolling Out](ApplyingIsNotRollingOut) — helm applies, the caller observes; the fixed fifteen-minute `--atomic --wait` that reverted a correct upgrade mid-startup-gate, and why a bigger timeout only moves the cliff
- [Probe Semantics](ProbeSemantics) — readiness, liveness and startup ask three different questions with three different remedies; why they get three paths and three tags
- [A Probe Must Answer Inside Its Own Timeout](AProbeMustAnswerInsideItsOwnTimeout) — `/health` reached 8-10 s against the 5 s the startup probe waits, so a healthy replica could never leave startup and was killed at its 3 h budget; why a startup timeout is the unrecoverable one, why a HEALTHY slow check is the one nothing could name, and the timing line the endpoint now publishes
- [What a Synthetic Probe May Assert](SyntheticProbeTargets) — a probe naming one deployment's installed content is broken by construction; the platform floor, the negative control that tells "absent" from "down", and reading the target's own declaration
- [Why a GC-Bound Pod Stays in Rotation](WhyAGcBoundPodStaysInRotation) — the GC's hard limit sits below the container limit, so a portal short of memory is defended rather than restarted
- [Runner Pools and Dispatch Queues](RunnerPoolsAndDispatchQueues) — two runner pools sharing all capacity; priority from the control instance's CI queue (express > trunk > gate > pr), dispatched in tier order with express headroom, re-orderable through MCP, failing open
- [CI Profile, November 2026](CiProfile2026-11) — measured wall-clock, runner-minutes and queue wait of core and MeshWeaver.Plugins CI over 3.25 days, and the ranked proposals (shell self-tests off the core critical path, combo verifier, gate NodeType recompile, the dispatch hold)
- [CI Profile, December 2026](CiProfile2026-12) — runner-minutes of the six fleet repositories over 24 hours, the cuts made (no blocking review wait in Plugins, the combo slots' Green ledger, no runner for the retired review-request path) and the owner items (a Plugins merge queue first)
- [The Clients Workflow Verdict](ClientsVerdict) — how core reports the path-filtered `Clients` workflow into the required check without a 3-minute wait per run: clients.yml's own trigger applied to the change set, a zero believed early only when that proves no run is coming, the old wait whenever it cannot
- [Self-hosted CI runners on AKS](SelfHostedRunners) — ARC beside the portals on one pool; three brakes, a negative priority class, and the reserve arithmetic that decides the cap
- [Candidate Release Protocol](CandidateReleaseProtocol)
- [Chart Drift — what a deploy actually does](ChartDriftSemantics)
- [Rendering a chart you are not allowed to fully configure](ChartDriftRenderWithoutSecrets) — 39 runs, 39 failures, zero verdicts: the check may hold two of the deploy's three value sources and the chart correctly refuses that subset; the placeholder that unblocks the render, the two-render proof that no compared object depends on it, and the bake gate that was off on both production namespaces the moment a verdict finally appeared
- [Configuring an instance from Aspire](ConfiguringAnInstanceFromAspire)
- [The Dependabot Secret Store](DependabotSecretStore)
- [Docker Hub in CI](DockerHubInCi) — hosted runners pull Docker Hub anonymously against a per-IP limit they share with every tenant; the runtime images CI jobs declare come from a digest-pinned GHCR mirror read with the job's own token, or the ACR copy where a job is already logged in; what is still out of scope
- [GitHub App Credentials](GitHubAppCredentials) — `meshweaver-cloud` writes to its own repo; every cross-repo READ mints from the read-only `fleet-reader`
- [Deployment env layers — what a record must be able to hold](DeploymentEnvLayers)
- [Removing a key from a Deployment record](RemovingAKeyFromTheRecord) — the record-owned manifest every deploy writes into the release, so a key the record stopped rendering is dropped deliberately while a hand-applied live-only value is still refused; the `HOSTING_RETIRE_VALUES` bootstrap for a release with no manifest
- [DeploymentInventory](DeploymentInventory)
- [Instance Telemetry](InstanceTelemetry) — every registered instance leaves its platform version and last-online stamp at its registry on the token exchange, and reports its error signatures there so they reach the fleet's bug-triage dispatch; what is collected, what is not, and the trust model
- [Deployment Options (AKS)](DeploymentOptions)
- [Environment Composition](EnvironmentComposition)
- [Feature Flags](FeatureFlags)
- [First-Run Setup](FirstRunSetup)
- [First-run setup on a PROVISIONED instance](FirstRunSetupOnAProvisionedInstance) — a fleet-provisioned instance boots configured and unadministerable; the wizard keys on "no storage" and the onboarding gate on "no admin grant", so neither fires
- [Image Cleanup](ImageCleanup)
- [Instance Identity and Setup](InstanceIdentityAndSetup)
- [Instance Lifecycle — State of Record](InstanceLifecycleStateOfRecord)
- [Instances](Instances)
- [Local memex on Colima k3s (Mac)](LocalColimaMac)
- [Mac local stack — on-device AI + local observability (M-series)](MacLocalStack)
- [Memex Cloud Deployment](MemexCloudDeployment)
- [Merge Queue Mechanics](MergeQueueMechanics)
- [The fleet's ONE CI process](FleetCiProcess) — the mechanism lives here as a lane or a shared script; a satellite carries a thin caller (verdict adoption, the lock resolver, the cancellation rule)
- [Operating from the portal, not the cluster](OperatingFromThePortal)
- [Operator Credentials Travel by Name](/Hosting/OperatorCredentialsByName) — the operator's only environment is a ConfigMap, so a step is handed a Key Vault object's NAME and reads the value with the identity it already runs as; why every database action failed at step 1 (Memex#132), why the CSI class built for it was consumed by nobody, and the one contract the Postgres steps now share with hosting-kv-ensure on both executors
- [The Payment Provider Contract](PaymentProviderContract)
- [Portal-AI Base Image](PortalAiBaseImage) — the base under every portal-ai and control image is named by its content and built by CD when absent, so a TFM move can never leave a .NET 11 host on a .NET 10 runtime (the first v4 control image did)
- [Secrets: Write-Only Entry, Split Identities](SecretsWriteOnlyEntry) — nobody touches Key Vault by hand: a write-only GUI per owning app, ONE governed writer identity that can list/set/delete but never read a value, a reader identity (the pods) that can only `get`, the write-time fingerprint tag, and the CI guard against new hand-run vault commands
- [Pre-Boot Service Substitution](PreBootServiceSubstitution)
- [Project Templates](ProjectTemplates)
- [Reading a Recurrence Reopen](ReadingARecurrenceReopen) — a bot reopen asserts two things and both fail independently; the 2026-09-17 wave measured, and the honest triple behind core's count
- [Reopening on Image Provenance](ReopeningOnImageProvenance) — the third reopen predicate: an occurrence counts only if it came from an image whose commit contains the fix, and why a staleness window would close live defects
- [Registry-key rotation — two phases, at the registry that holds the instance](RegistryKeyRotation)
- [The Release Event Bus](ReleaseEventBus)
- [Release Failure Classes](ReleaseFailureClasses) — one log line carried four unrelated defects, so its issue could never be closed; what an incident's identity is really computed from (including the second line that never reaches it) and the rule that puts the failure CLASS in the template
- [The Release Gate's Denominator](ReleaseGateDenominator)
- [Release to Production — the whole path](ReleaseToProductionPipeline)
- [Renaming a Required Status Check](RenamingARequiredCheck)
- [Repository Topology](RepositoryTopology)
- [The Release Wave — one emitter, and who resolves the digest](TheReleaseWave)

### Contributing docs

- **Start here:** [Authoring Documentation](AuthoringDocumentation)
- [Docs Follow The Functionality](DocsFollowTheFunctionality) — which repo a page belongs in, and what pins the rest here
- [Specifying Software](SpecifyingSoftware)
- [Glossary](/Doc/Glossary)
- [Developing from within MeshWeaver](DevelopingFromMeshWeaver)
- [Shared Rule Blocks](SharedRuleBlocks)
- [Incidental Findings](IncidentalFindings) — the defect you did not come for: the three tests that decide, what a filed issue owes, and why turning aside costs twice
- [Governed Autonomy](GovernedAutonomy) — do, file, govern or ask: the four responses to an instruction, and why the test is reversibility rather than importance

### Licensing

- **Start here:** [Dependency Licensing](DependencyLicensing) — Apache-2.0/MIT compatible only; the CI gate that enforces it
- [Dependency Major Upgrades](DependencyMajorUpgrades) — the five things a green `-warnaserror` build cannot see at a major boundary (in-mesh source, authored content, the satellites that import this repo's package list, behaviour behind an unchanged signature, and rules an analyzer would have enforced had the build actually loaded it), the differential method that replaces them, and the ledger of boundaries actually crossed

## Getting started

New to the platform? Read [Specifying Software](SpecifyingSoftware) to learn how to write iterative specifications closely aligned with implementation, skim the [Glossary](/Doc/Glossary) for the vocabulary, then explore the full catalog of architecture topics above.
