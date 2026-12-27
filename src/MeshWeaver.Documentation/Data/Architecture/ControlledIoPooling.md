---
NodeType: Markdown
Name: "Controlled I/O Pooling — bounding the async edge"
Abstract: "Hub and grain code is single-threaded and turn-based; genuine I/O (file system, blob, HTTP, compile, process) must run off that scheduler, on the shared ThreadPool, and bounded so a fan-out can't exhaust handles/sockets or starve Orleans. IIoPool is the one hidden primitive that does this — a bounded gate plus off-scheduler subscribe, for every resource class, generalizing the connection-pool governor Postgres had to those that carry no pool of their own."
Icon: "<svg viewBox='0 0 24 24' xmlns='http://www.w3.org/2000/svg'><rect width='24' height='24' rx='4' fill='#00695c'/><rect x='4' y='5' width='16' height='3' rx='1.5' fill='white'/><rect x='4' y='10.5' width='11' height='3' rx='1.5' fill='white'/><rect x='4' y='16' width='6' height='3' rx='1.5' fill='white'/></svg>"
Authors:
  - "Roland Buergi"
Tags:
  - "Architecture"
  - "Threading"
  - "IO"
  - "Orleans"
---

> **Read first:** [Asynchronous Calls](/Doc/Architecture/AsynchronousCalls) and [Orleans Task Scheduler](/Doc/Architecture/OrleansTaskScheduler). This page is the I/O-edge counterpart to those two — where the actor model meets real, blocking work.

## The problem

Every hub is an actor running on a **single-threaded, turn-based scheduler** — the Orleans grain scheduler for the root hub, `TaskScheduler.Default` for every other hub. That single-threading is a guarantee about *state*, not a claim that the process has one thread: the same process owns the multi-threaded .NET ThreadPool.

Genuine I/O at the leaves — a file read, a blob download, an HTTP call, a Roslyn compile, a `Process.Start` — must therefore satisfy two requirements:

1. **Run off the hub scheduler.** A bare `await` inside a handler captures `TaskScheduler.Current` and queues its continuation back onto the hub's single turn — blocking the action block, or (across hubs that share a scheduler) deadlocking. The work has to be handed explicitly to the ThreadPool.
2. **Be bounded.** Without a cap, a mesh of thousands of per-node hubs can each subscribe to the same kind of I/O at once, issuing thousands of concurrent file handles or sockets. This exhausts the resource and — for sync-blocking work — triggers ThreadPool thread-injection that starves the very pool Orleans' grain turns rely on.

Postgres had half of this already: Npgsql's connection pool (`MaxPoolSize`, sized per role) is a real concurrency governor for DB work. What it never provided is requirement 1 — the old `Observable.FromAsync(work, Scheduler.Default)` sites did **not** get the round-trip off the hub scheduler, because `FromAsync`'s scheduler argument schedules *notification delivery*, not where the function is invoked (see "The hybrid governor" below). File system, blob, HTTP, compile, and process carry no pool of their own and had neither half. `IIoPool` supplies both, uniformly: off-scheduler by construction, and bounded per resource class.

---

<svg viewBox="0 0 760 340" xmlns="http://www.w3.org/2000/svg" style="width:100%;max-width:760px;height:auto;display:block;margin:20px auto;">
  <defs>
    <marker id="arr" markerWidth="8" markerHeight="8" refX="6" refY="3" orient="auto">
      <path d="M0,0 L0,6 L8,3 z" fill="currentColor" fill-opacity=".6"/>
    </marker>
  </defs>
  <rect x="20" y="40" width="130" height="60" rx="10" fill="#1565c0"/>
  <text x="85" y="65" text-anchor="middle" font-family="sans-serif" font-size="12" fill="#fff" font-weight="bold">Hub</text>
  <text x="85" y="82" text-anchor="middle" font-family="sans-serif" font-size="11" fill="#bbdefb">(single-threaded</text>
  <text x="85" y="96" text-anchor="middle" font-family="sans-serif" font-size="11" fill="#bbdefb">turn scheduler)</text>
  <rect x="20" y="160" width="130" height="60" rx="10" fill="#1565c0"/>
  <text x="85" y="185" text-anchor="middle" font-family="sans-serif" font-size="12" fill="#fff" font-weight="bold">Hub</text>
  <text x="85" y="202" text-anchor="middle" font-family="sans-serif" font-size="11" fill="#bbdefb">(single-threaded</text>
  <text x="85" y="216" text-anchor="middle" font-family="sans-serif" font-size="11" fill="#bbdefb">turn scheduler)</text>
  <rect x="20" y="270" width="130" height="44" rx="10" fill="#37474f"/>
  <text x="85" y="288" text-anchor="middle" font-family="sans-serif" font-size="11" fill="#cfd8dc">more hubs</text>
  <text x="85" y="305" text-anchor="middle" font-family="sans-serif" font-size="11" fill="#cfd8dc">(N per process)</text>
  <line x1="155" y1="70" x2="230" y2="128" stroke="currentColor" stroke-opacity=".5" stroke-width="1.5" marker-end="url(#arr)"/>
  <line x1="155" y1="190" x2="230" y2="148" stroke="currentColor" stroke-opacity=".5" stroke-width="1.5" marker-end="url(#arr)"/>
  <line x1="155" y1="292" x2="230" y2="165" stroke="currentColor" stroke-opacity=".5" stroke-width="1.5" marker-end="url(#arr)"/>
  <rect x="230" y="110" width="140" height="70" rx="10" fill="#6a1b9a"/>
  <text x="300" y="133" text-anchor="middle" font-family="sans-serif" font-size="12" fill="#fff" font-weight="bold">IIoPool</text>
  <text x="300" y="150" text-anchor="middle" font-family="sans-serif" font-size="11" fill="#e1bee7">SemaphoreSlim</text>
  <text x="300" y="165" text-anchor="middle" font-family="sans-serif" font-size="11" fill="#e1bee7">concurrency gate</text>
  <line x1="370" y1="145" x2="420" y2="100" stroke="currentColor" stroke-opacity=".5" stroke-width="1.5" marker-end="url(#arr)"/>
  <line x1="370" y1="145" x2="420" y2="145" stroke="currentColor" stroke-opacity=".5" stroke-width="1.5" marker-end="url(#arr)"/>
  <line x1="370" y1="145" x2="420" y2="195" stroke="currentColor" stroke-opacity=".5" stroke-width="1.5" marker-end="url(#arr)"/>
  <rect x="420" y="65" width="140" height="50" rx="10" fill="#00695c"/>
  <text x="490" y="85" text-anchor="middle" font-family="sans-serif" font-size="12" fill="#fff" font-weight="bold">ThreadPool worker</text>
  <text x="490" y="102" text-anchor="middle" font-family="sans-serif" font-size="11" fill="#b2dfdb">Invoke (async)</text>
  <rect x="420" y="120" width="140" height="50" rx="10" fill="#00695c"/>
  <text x="490" y="140" text-anchor="middle" font-family="sans-serif" font-size="12" fill="#fff" font-weight="bold">ThreadPool worker</text>
  <text x="490" y="157" text-anchor="middle" font-family="sans-serif" font-size="11" fill="#b2dfdb">InvokeBlocking (CPU)</text>
  <rect x="420" y="175" width="140" height="50" rx="10" fill="#00695c"/>
  <text x="490" y="195" text-anchor="middle" font-family="sans-serif" font-size="12" fill="#fff" font-weight="bold">ThreadPool worker</text>
  <text x="490" y="212" text-anchor="middle" font-family="sans-serif" font-size="11" fill="#b2dfdb">InvokeStream</text>
  <line x1="560" y1="90" x2="605" y2="90" stroke="currentColor" stroke-opacity=".5" stroke-width="1.5" marker-end="url(#arr)"/>
  <line x1="560" y1="145" x2="605" y2="145" stroke="currentColor" stroke-opacity=".5" stroke-width="1.5" marker-end="url(#arr)"/>
  <line x1="560" y1="200" x2="605" y2="200" stroke="currentColor" stroke-opacity=".5" stroke-width="1.5" marker-end="url(#arr)"/>
  <rect x="605" y="60" width="130" height="50" rx="10" fill="#e65100"/>
  <text x="670" y="80" text-anchor="middle" font-family="sans-serif" font-size="12" fill="#fff" font-weight="bold">HTTP / Blob</text>
  <text x="670" y="97" text-anchor="middle" font-family="sans-serif" font-size="11" fill="#ffe0b2">cap: 16 / 32</text>
  <rect x="605" y="118" width="130" height="50" rx="10" fill="#bf360c"/>
  <text x="670" y="137" text-anchor="middle" font-family="sans-serif" font-size="12" fill="#fff" font-weight="bold">Compile / Process</text>
  <text x="670" y="154" text-anchor="middle" font-family="sans-serif" font-size="11" fill="#ffe0b2">cap: nCPU / 4</text>
  <rect x="605" y="175" width="130" height="50" rx="10" fill="#4e342e"/>
  <text x="670" y="194" text-anchor="middle" font-family="sans-serif" font-size="12" fill="#fff" font-weight="bold">FileSystem</text>
  <text x="670" y="211" text-anchor="middle" font-family="sans-serif" font-size="11" fill="#d7ccc8">cap: nCPU</text>
  <text x="85" y="16" text-anchor="middle" font-family="sans-serif" font-size="11" fill="currentColor" fill-opacity=".55">Hubs (actor model)</text>
  <text x="300" y="16" text-anchor="middle" font-family="sans-serif" font-size="11" fill="currentColor" fill-opacity=".55">Pool gate</text>
  <text x="490" y="16" text-anchor="middle" font-family="sans-serif" font-size="11" fill="currentColor" fill-opacity=".55">ThreadPool</text>
  <text x="670" y="16" text-anchor="middle" font-family="sans-serif" font-size="11" fill="currentColor" fill-opacity=".55">I/O resources</text>
  <rect x="20" y="245" width="130" height="4" rx="2" fill="currentColor" fill-opacity=".15"/>
  <line x1="150" y1="145" x2="230" y2="145" stroke="currentColor" stroke-opacity=".15" stroke-dasharray="4,3" stroke-width="1"/>
</svg>

*IIoPool routes all I/O leaves off the hub scheduler onto bounded ThreadPool workers, with per-resource concurrency caps.*

---

## 🚨🚨🚨 ABSOLUTE: `Observable.FromAsync` is NEVER tolerated

**`Observable.FromAsync(...)` is FORBIDDEN everywhere in `src/` — no exceptions.** Not for storage, not for Postgres, not for "it already runs off the scheduler", not for a one-off. There is exactly **one** place the call may appear in the entire codebase: sealed *inside* `IoPool` (the primitive). Anywhere else it is a defect to be removed. Every genuine async/blocking I/O leaf goes through `IIoPool`.

A bare `Observable.FromAsync` only schedules *notification delivery*. It invokes the function's synchronous prologue on the **subscribing thread** — which is the hub/grain scheduler when the subscribe happens mid-handler — and applies no concurrency bound. That is the entire bug class this primitive exists to kill.

```csharp
// ❌ FORBIDDEN — runs the prologue on the subscriber (hub) thread, unbounded
=> Observable.FromAsync(ct => httpClient.SendAsync(req, ct));

// ✅ REQUIRED — routed through the resource-class pool: off the hub scheduler, bounded
=> _httpPool.Invoke(ct => httpClient.SendAsync(req, ct));
```

Pick the method by leaf kind:

| Method | Use for |
|---|---|
| `Invoke` | Genuinely-async leaves (HTTP, blob, DB, async file) |
| `InvokeBlocking` | Sync-blocking / CPU leaves (Roslyn compile, `File.ReadAllBytes`, `Process`) |
| `InvokeStream` | `IAsyncEnumerable` sources (partition objects, etc.) |

There is no "out of scope" residue. If you find yourself typing `Observable.FromAsync`, stop: the answer is an `IIoPool` call (or, for an idempotent one-shot, the promise-cache below). The only `FromAsync` that survives a review is the one inside `IoPool` itself.

### Promise-cache for idempotent one-shots

For work that should run **at most once** and then be observed by many (schema provisioning, a connect handshake, a container-ready probe), hold the eager `pool.Run(...)` observable in an **instance** `PromiseCache<TKey, TValue>` — or `PromiseSlot<TValue>` when there is only one — never static:

```csharp
// PostgreSqlPartitionStorageProvider.EnsurePartitionProvisioned — the canonical example.
// First caller kicks the CREATE SCHEMA off on the per-adapter pool; every later subscriber
// replays the cached completion. No Observable.FromAsync at the call site.
private readonly PromiseCache<string, Unit> _provisioned = new(StringComparer.OrdinalIgnoreCase);

public IObservable<Unit> EnsurePartitionProvisioned(string @namespace) =>
    _provisioned.GetOrAdd(schema, _ =>
        _ioPool.Run(ct => EnsureSchemaAsync(def, ct)).Select(_ => Unit.Default));

// The keyless variant — McpRemoteMeshClient's connect handshake.
private readonly PromiseSlot<McpClient> _connect = new();
private IObservable<McpClient> Connect() => _connect.GetOrCreate(() => _pool.Run(ConnectAsync));
```

`pool.Run` is `ReplaySubject`-backed (see [IoPoolExtensions](#hidden-inside-the-interfaces)) — eager, single-run, replays to all. That is the "promise pattern": the cache entry *is* the promise. (`pool.RunBlocking` is the same for a sync-blocking leaf.)

#### 🚨 Why this is a type and not a `ConcurrentDictionary`

**A `ReplaySubject` latches _terminals_, `OnError` included.** So the older recipe — the eager observable in a bare `ConcurrentDictionary<key, IObservable<T>>` — turned **one transient fault into a permanent one**: the entry replayed that same exception to every later subscriber for the life of the process, and nothing ever re-attempted. `Replay(1).AutoConnect(1)` and `Replay(1).RefCount()` latch identically — one already-terminated subject behind the connectable.

That is not a corner case; it shipped **eight** times before it was fixed in the recipe (#1369), and its worst instance made a partition permanently un-provisionable after a single connect blip — every later write `42P01`-ing until the pod was restarted. `PromiseCache` exists so the next one-shot someone writes gets the cure for free.

What the type guarantees, and what you must not undo:

| Rule | Why |
|---|---|
| **Cache success, evict failure** | A retry must be a genuinely NEW attempt, never a replay of the old terminal. |
| **Never a retry loop / timer / poller** | Eviction means only "the next caller who asks will try again". Nothing re-attempts on its own — that self-driving shape is the resubscribe storm that took prod down on 2026-06-08. |
| **The caller still sees the error** | Eviction does not swallow the fault. The subscriber that hit it gets it; the *cache* just stops serving it to everyone after. |
| **Eviction is pair-exact** | Several subscribers can be attached when the fault arrives, and a healthy replacement may already be in flight by the time the last of them reacts. Removing by key alone would drop it. |
| **In-flight entries are never evicted** | Eviction is driven by the terminal `OnError`, so concurrent callers keep sharing the single attempt. A caller that subscribes between the fault and the removal sees that fault — it was concurrent with the failing attempt. |
| **The factory runs once per stored entry** | `pool.Run` is EAGER, so a `ConcurrentDictionary.GetOrAdd` factory invoked twice and discarded once would have fired a real, unobserved round-trip (a duplicate `CREATE SCHEMA`, an orphaned CLI subprocess). Each entry's `Lazy` closes that. |
| **Instance field, never static** | Its lifetime must be the mesh's — see [No Static State](/Doc/Architecture/NoStaticState). |

Internally the eviction is attached with `Do`, never a bookkeeping `Subscribe`: subscribing would be the `AutoConnect(1)` first subscriber and would connect chains nobody asked for. `Invalidate(key)` exists for a real domain invalidation (the partition was dropped) — not for test isolation, which a mesh-scoped instance never needs.

Contract pinned by `PromiseCacheFaultEvictionTest` (test/MeshWeaver.Hosting.Test) and, end-to-end against a real Postgres, `PartitionProvisioningFaultRecoveryTests`.

---

## The primitive

`IIoPool` (in `MeshWeaver.Mesh.Threading`) is the single sealed boundary between the hub schedulers and the I/O. It is **hidden inside the leaf adapters** — public signatures stay `IObservable<T>`; callers never see a pool.

```csharp
public interface IIoPool
{
    // Genuinely-async leaf (blob, HTTP, async file, DB round-trip).
    IObservable<T> Invoke<T>(Func<CancellationToken, Task<T>> io);

    // Sync-blocking / CPU leaf (File.ReadAllBytes, Roslyn compile, Process).
    IObservable<T> InvokeBlocking<T>(Func<CancellationToken, T> work);

    // IAsyncEnumerable leaf (partition objects), bridged to a bounded observable.
    IObservable<T> InvokeStream<T>(Func<CancellationToken, IAsyncEnumerable<T>> source);

    int CurrentInFlight { get; }   // diagnostics / tests only
}
```

All three return **cold** observables: the work runs on `Subscribe`, a pool slot is taken only on `Subscribe`, and released when the operation completes, errors, or is unsubscribed. This keeps the `MeshWeaver.Mesh.RequireSubscribe` semantics accurate — a never-subscribed leaf never takes a slot and never runs.

### The hybrid governor

The concurrency cap is enforced two ways, chosen per leaf kind:

| Leaf kind | Mechanism | Why |
|---|---|---|
| **Genuinely-async** (`Invoke`, `InvokeStream`) | `SemaphoreSlim` async gate, then `.SubscribeOn(TaskPoolScheduler.Default)` | The gate caps **in-flight ops**; the ThreadPool thread is *released during the await*, so a cap of 32 network ops uses ~0 threads while waiting. `SubscribeOn` moves the whole subscribe — gate wait and the function's synchronous prologue — onto the ThreadPool, so it never runs on the calling hub scheduler. (`FromAsync`'s own scheduler argument only schedules *notification delivery*, not where the function is invoked — hence `SubscribeOn`, exactly as `MeshQuery` does.) |
| **Sync-blocking / CPU** (`InvokeBlocking`) | Dedicated `LimitedConcurrencyLevelTaskScheduler` | Blocking work holds a real thread for its whole duration. The limited-concurrency scheduler runs at most *cap* leaves at a time, **on threads it starts itself** (`mw-io-lane`; the CPU lane's are `mw-cpu-lane`), never ThreadPool workers, and KEEPS them parked between bursts until the pool is disposed — a thread exit per burst was the trigger of a CoreCLR defect, see [Collectible Thread-Static Handle Reuse](../CollectibleThreadStaticHandleReuse). It used to BORROW pool workers, and a cap never protected the pool: with caps up to 256 over a pool whose minimum is the core count, a burst of blocking reads held every worker the grain turns need — see [Blocking Leaves Off the ThreadPool](../BlockingLeavesOffTheThreadPool). |

> The two shapes use threads differently, on purpose. **Async leaves reuse the ThreadPool the framework already uses**, with a governor in front of it — they hold a worker only between awaits, which is what the pool is built for. **Blocking leaves do not touch the ThreadPool at all**: they run on dedicated threads the pool's scheduler starts (one per concurrent drain loop, kept parked between bursts and exiting only when the pool is disposed), because a blocked thread is exactly what Orleans cannot coordinate with when it is one of its own workers. The thread COUNT is the same either way — a burst of N blocking leaves needs N threads — but a borrowed worker is taken from the grain turns and replaced only by the pool's slow injection, while a started thread is taken from no one.

### 🚨 A parked lane holds nothing it ran

A KEPT thread is a long-lived GC root, so whatever its parked stack still references stays alive for
as long as the lane is idle. The lane loop therefore runs each take-and-execute in a method of its own
(`LimitedConcurrencyLevelTaskScheduler.RunOne`, never inlined) that RETURNS before the next park; the
loop's own frame holds no task.

**Measured.** With the take and the execute inlined in the loop, a heap dump of
`ModuleLiveSwapTest` on a Debug build found the retired module generation's ONLY root in the parked
lane's frame: two temporaries of the previous iteration — the dequeued `LinkedListNode<Task>` and the
`Task<SwapPlan>` itself — whose RESULT named the generations the swap retires. A `Task` drops its
delegate once it has run but keeps its result while it is reachable, so the collectible context
stayed loaded until the lane happened to run something else. Every "the old generation is collected"
assertion in `MeshWeaver.Compiler.Pipeline.Test` (`ModuleLiveSwapTest`, `ModuleBuilderHookSwapTest`,
`ModuleRootServicesSwapTest`) failed on a Debug build of unchanged `main` for this reason, alone and in
the suite, and passed in Release, where the JIT reports those slots dead — so the measurement depended
on the build configuration, not on the reference graph. `AParkedLaneHoldsNothingItRanTest` pins it:
a leaf's result is collectible once the lane has parked (red on a Debug build with `RunOne` inlined
back).

---

## Named pools and caps

Pools are keyed by resource class and resolved lazily from `IoPoolRegistry` (a mesh-scoped singleton, disposed with the mesh — no static state). Caps come from `IoPoolOptions`, with sensible defaults that a host can override via `AddIoPools(o => o with { Blob = 64 })` without any call-site change.

Defaults below are the values on `IoPoolOptions` — read that record for the reasoning behind each
one, which is often *not* "how much parallelism can this resource take".

| Pool (`IoPoolNames`) | Default cap | What the cap is for |
|---|---|---|
| `FileSystem` | 256 | Runaway-fan-out stop. Async leaves release the thread during the await; sync directory walks are not pooled at all |
| `Blob` | 128 | Same — async, thread released during await |
| `Http` | 16 | A real throttle on outbound calls |
| `LogStore` | **1** | Range reads against the log store (Loki `query_range`). A real throttle, separate from `Http` — see below |
| `Ai` | 256 | Runaway-fan-out STOP, not a throttle. A round holds its slot for the whole round, and a *delegating* round holds one while awaiting a sub-round that needs its own |
| `AgentStore` | 128 | Deliberately independent of `Ai`: a store call runs inside a tool call inside a round that already holds an `Ai` slot. Re-entering the same bounded pool is the nested-gate deadlock |
| `Query` | 256 | Drain hook, not a throttle — the slot is held only for the bounded subscribe window |
| `Layout` | 256 | Drain hook, as `Query` (a page renders many nested areas at once) |
| `Routing` | 256 | Isolation boundary — see below |
| `Compile` | `Environment.ProcessorCount` | CPU-bound |
| `CompileCpu` | `Environment.ProcessorCount` | The CPU LANE: its `InvokeBlocking` leaves run on DEDICATED threads, never ThreadPool workers — Roslyn binds and emits only, and a leaf may not call a pool or read the mesh. Separate from `Compile` so an emit can never queue behind a kernel script waiting for it. See [Compiling Off the ThreadPool](../CompileOffTheThreadPool) |
| `KernelScript` | 256 | A kernel cell's EXECUTION and its session warm-up wait — user code that awaits. A drain hook, not a throttle. Never `Compile`: a script waiting on another async `Compile` leaf (another cell's kernel, a language-service compile) would otherwise hold a slot across the wait (the nested-gate deadlock). See [Compiling Off the ThreadPool](../CompileOffTheThreadPool) |
| `Process` | 4 | Heavy external processes |
| `pg:{provider}` / `sf:{provider}` (writes) | **1** | Half a connection BUDGET, not a mirror of one connection — see the pairing note below |
| `pg-write:{provider}` | 16 (`IoPoolOptions.PostgresWrite`) | The TOTAL of the Postgres per-schema write lanes: each node write takes a slot of this budget from inside its schema's lane, so lanes waiting on a database lock cannot exhaust the shared connection pool (MeshWeaver#7464) |
| `pg-read:{provider}` / `sf-read:{provider}` | 16 | The other half: keeps read fan-out below the shared connection pool's `MaxPoolSize` so reads can't starve writes |
| anything else | `Environment.ProcessorCount` | `IoPoolOptions.Default` |

Note the prefix-shadowing order in `MaxConcurrencyFor`: `pg-read:` is tested **before** `pg:`
(and `sf-read:` before `sf:`), because the read prefix also starts with the write prefix.

**`LogStore` queues wide log reads in the caller, where waiting is free.** A range read is not one
request to the log store. Its query frontend splits the window by time, runs the pieces in parallel,
and admits them through a bounded per-tenant queue; a full queue answers
`429 too many outstanding requests`, and a read that was admitted behind other reads' pieces can
spend its whole budget waiting. Through `Http` one process could put sixteen such reads on the store
at once. Measured on the control instance on 2026-10-11 (MeshWeaver#5717): three `Logs` actions, each
a 72-hour window, were filed within five seconds while other sessions' wide reads were running, and
all three answered 429 in the same second — the same refusal, and the 45-second budget timeouts beside
it, that the incident record had been attributing to "Loki capacity" since 2026-09-24. So range reads
go through their own pool with ONE slot per process: the reads of a process run one after another, the
store's parallelism is spent on the read in hand, and a read's own budget starts when it gets the
slot. What this does NOT bound: other processes — every replica of a control instance has its own
pool, and the log watcher's short tail polls are not behind it — and the store's own queue length,
which is its configuration (`deploy/aks/scripts/values.observability.yaml`) and was not read for this
change.

**`Routing` is an ISOLATION boundary, not a throttle.** `RoutingGrain` is `[StatelessWorker(1)]` and
non-reentrant, so a silo has exactly ONE routing turn — and Orleans' request timeout applies to
callers *waiting on* a grain, never to the turn itself. Anything the turn does inline is therefore
unbounded by construction and blocks every other message the silo needs to route. Prod (2026-08-07) had one `RouteMessage` turn executing for `06:00:22` with `NonReentrancyQueueSize=541`;
Orleans' own diagnostics showed the work item still `Running` with `Total processed` frozen — i.e.
`RouteMessage` had never returned, it was blocked in its own synchronous body. The cure is structural
(you cannot time out a synchronously blocked thread): `RouteMessage` captures its activation-bound
handles and hands the composed route to this pool via `SubscribeThroughPool`, so a leg that never
terminates costs one slot and nothing else. See issue #1028.

---

## Hidden inside the interfaces

A leaf resolves its pool from the mesh-scoped registry — for a hub-attached leaf via
`hub.ServiceProvider.GetService<IoPoolRegistry>()`, and for an adapter constructed at a composition
root via a **required** `IoPoolRegistry` constructor parameter (see the ledgerless-Unbounded rule
below — an optional parameter with a `?? IoPool.Unbounded` fallback is the shape that let a whole
mesh's file I/O escape the teardown drain). Each leaf reads uniformly:

```csharp
// HTTP leaf (McpRemoteMeshClient) — was Observable.FromAsync(async ct => …).
// Connect() is the promise-cached one-shot handshake (pool.Run, ReplaySubject-backed);
// each call composes off it with SelectMany, so the handshake runs once for all callers.
public IObservable<MeshNode?> Get(string path)
    => Connect().SelectMany(client =>
        _pool.Invoke(async ct => Parse(await client.CallToolAsync("get", …, ct)
            .ConfigureAwait(false))));

// CPU / process leaf — InvokeBlocking on the dedicated limited-concurrency scheduler
=> _compilePool.InvokeBlocking(ct => RunRoslynScript(…));   // KernelExecutor
=> _processPool.InvokeBlocking(ct => RunTestsCore(…));      // MeshPlugin.RunTests
```

`IoPool.Unbounded` is a stateless offload onto the ThreadPool with no cap — and, crucially, **no
ledger**: its `CurrentInFlight` is unconditionally `0`, so I/O on it is invisible to every teardown
drain and quiescence hold (see "`IoPool.Unbounded` is LEDGERLESS" below). It is an immutable
constant, not a cache. Pools come from the mesh-scoped `IoPoolRegistry` (registered by
`MeshBuilder.AddIoPools()`), resolved from the owning hub's `ServiceProvider` or injected via the
leaf's constructor — and for adapters constructed at composition roots the registry is a
**required** constructor parameter with a loud failure when the provider lacks one, never an
optional parameter with a silent `?? IoPool.Unbounded` fallback (that shape is how the FutuRe
mesh's entire file I/O escaped the teardown drain, issue #613).

---

## Streaming an agent response into a cell — the precise process

> **Invariant: the thread hub must never block.** A blocked thread turn stops answering `GetData` / `GetPermission` / tool-call responses for its *own* output cell — so the response never renders and the round wedges (`GetDataRequest@{thread}/{cell}` pending for tens of seconds, `GetPermissionRequest` timing out). That **is** the entire "harness doesn't work after submit" symptom. **Therefore the streaming round runs in the I/O pool, never on the thread turn.** The pool is not an optimisation here — it is the mechanism that keeps the actor's single turn free while the multi-second LLM enumerable drains on a bounded ThreadPool worker.

An LLM round is the archetypal `InvokeStream` leaf: `IChatClient.GetStreamingResponseAsync(...)` returns an `IAsyncEnumerable<ChatResponseUpdate>` — a genuine async I/O source that must run **off the thread hub's scheduler** and be **bounded**, exactly like a blob download or an HTTP call. It is never consumed with a bare `Task.Run(async () => await foreach …)` on (or launched from) the hub turn: that runs the enumerator's continuations under the grain scheduler, and a tool call that needs the same scheduler to answer then deadlocks against the in-flight `await foreach`. That is the "harness hangs after submit" failure — the thread hub stops answering `GetData`/`GetPermission` for its own output cell.

The correct path is exactly **three steps**, and the **output cell is the rendezvous**: the pool writes it, the GUI reads it, and neither blocks on the other.

**1 — Resolve the output cell and mark it streaming.** The round's last entry in `MeshThread.Messages` is the assistant output cell; its path is `{threadPath}/{ActiveMessageId}`. Confirm the last cell *is* the output (assistant) cell, take that as the streaming target, and flip its `Status` to `Streaming` so the GUI renders a live cell:

```csharp
// thread.ActiveMessageId is the canonical handle; the full output path derives from it.
var output = $"{threadPath}/{thread.ActiveMessageId}";   // the last (assistant) cell in Messages
workspace.GetMeshNodeStream(output).Update(node =>
        node with { Content = ((ThreadMessage)node.Content) with { Status = ThreadMessageStatus.Streaming } })
    .Subscribe(_ => { }, ex => logger.LogWarning(ex, "mark-streaming failed for {Path}", output));
```

**2 — Stream *in the pool*, writing each chunk to the cell's sync stream.** Consume the LLM `IAsyncEnumerable` through `IIoPool.InvokeStream` (off the hub scheduler, bounded — never `Task.Run`), and fold every chunk into the output cell via `GetMeshNodeStream(output).Update(...)`. The owning cell hub serialises the writes on its single-threaded action block (no race, no clobber), and the grain scheduler stays free to answer the round's tool-call responses:

```csharp
var acc = new StringBuilder();
ioPool.InvokeStream(ct => chatClient.GetStreamingResponseAsync(messages, options: null, ct))
    .Sample(StreamingSampleInterval)        // one cell write per sampled tick, NOT per token
    .Subscribe(
        update =>
        {
            acc.Append(update.Text);
            workspace.GetMeshNodeStream(output).Update(node =>
                    node with { Content = ((ThreadMessage)node.Content) with { Text = acc.ToString() } })
                .Subscribe(_ => { }, ex => logger.LogWarning(ex, "stream write failed for {Path}", output));
        },
        ex => SetCellStatus(output, ThreadMessageStatus.Error),
        () => SetCellStatus(output, ThreadMessageStatus.Completed));   // terminal: flip Status once
```

**3 — The GUI subscribes to the same cell stream.** The Blazor view databinds the output cell with `GetMeshNodeStream(output)` (or `GetRemoteStream<MeshNode>`), rendering `Content.Text` as it grows and reacting to the terminal `Status`. It reads the **exact node the pool is writing** — the cell is the single source of truth, so there is no second channel to reconcile.

Why this is deadlock-free, point by point: the enumerator runs on a **pool** ThreadPool worker (step 2), never the grain turn, so an in-flight tool call still gets the scheduler. The cell writes go through the **owning hub's serialised action block** via the stream handle — a non-blocking cross-hub patch, not a synchronous wait. The GUI **only reads** (step 3). Three actors, one cell, no one blocks another.

> 🚫 **The anti-pattern this replaces.** `Task.Run(async () => { await foreach (var u in client.GetStreamingResponseAsync(…)) cell.Update(…); })` *looks* offloaded, but it (a) is **unbounded** — N concurrent rounds spawn N enumerators with no governor — and (b) bypasses `IIoPool`, so it is invisible to the pool's diagnostics and cancellation, and any synchronous wait on the output cell from the hub turn (e.g. a sync-handshake read of a cell that isn't reachable yet) still wedges the hub. Route the enumerable through `InvokeStream`; the offload, the bound, and the cancellation come for free.

---

## 🚨 A tool call runs INSIDE the leaf — so its `Task` must observe the token

The round in the previous section holds **one gate permit for its whole duration**, and a tool call
happens *inside* that `await foreach`. So the tool's `Task<string>` is not a detail of the agent
loop — it is the thing standing between `Drain()` and a real join.

Agent tools are `Task`-returning by contract (`AIFunctionFactory` needs a Task-returning delegate),
and the usual shape bridges an observable to it with a `TaskCompletionSource`. That bridge is the
one sanctioned Task boundary here — but **the token that is bound into the tool's
`CancellationToken` parameter must be able to settle it.** It is the round's token: linked to the
user's Stop (`executionCts`) *and* to the pool token that `IoPool.Drain()` cancels.

```csharp
var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
// Everything the wait holds — subscriptions AND the cancellation registration — in one bag,
// released by whichever terminal fires first.
var pending = new CompositeDisposable();
void Settle(Func<bool> set) { if (set()) pending.Dispose(); }

pending.Add(cancellationToken.Register(() => Settle(() => tcs.TrySetCanceled(cancellationToken))));
pending.Add(source.Subscribe(r => Settle(() => tcs.TrySetResult(r)), …));
return tcs.Task;
```

**Why a timeout is not a substitute.** `delegate_to_agent` had a 10-minute backstop on one of its
two completion paths and none on the other. Ten minutes is 20× the 30 s `DrainTimeout`, so from
teardown's point of view a backstop that generous is indistinguishable from no exit at all: the
parked continuation keeps its permit, `Drain()` sits out its budget, reports a leaked leaf, and the
scope is disposed (and collectible node ALCs unloaded) over live code. The user-visible half of the
same defect is that **Stop does nothing** — the round is parked in a Task the Stop cannot reach.

Cancel rather than resolve an error string: `ThreadExecution`'s
`catch (OperationCanceledException) when (executionCts.IsCancellationRequested || poolCt.IsCancellationRequested)`
classifies that as the graceful shutdown/stop it is, so the round settles `Cancelled` instead of
writing a false "#147 streaming exceeded the maximum round duration" into the user's response cell.

Pinned by `DelegationCancellationTest` (unit) and `DelegationDrainJoinsParkedToolCallTest`
(integration — a delegation that never resolves, asserting `DrainAll() == 0`), the sibling of
`AiPoolDrainJoinsRoundTest` for a round parked on the model call.

### 🚨 And when the inner call takes NO token, project the token onto the WAIT

The section above assumes the leaf's work *has* a `CancellationToken` parameter to bind. Plenty
does not — Orleans' `StreamSubscriptionHandle.UnsubscribeAsync()` takes none at all, and neither do
most reactive-SDK bridges. **That is not an exemption**: `Invoke` is `return await io(ct)` and the
gate permit is released in that `await`'s `finally`, so a task that cannot observe `ct` holds its
permit for as long as the underlying call takes, whatever the drain does. `IoPool.Disposed` never
fires, and the silo's bounded join reports over live work.

The remedy is to stop AWAITING it rather than to cancel it:

```csharp
// the inner call takes no token — project the pool's token onto the wait instead
pool.Invoke(ct => theUncancellableCall().WaitAsync(ct));
```

**Two things make that a fix and not a shrug.** First, the thing the join exists to prevent is a
*pool thread* still executing a collectible node ALC's types when that ALC is unloaded; abandoned
work that runs on another runtime's own threads over its own types is not that hazard, while the
held permit is — it is what makes the silo release over every OTHER leaf too. Second, the
abandonment must be **reported**: a leaf that settles on its token and then says nothing has traded
a loud teardown residual for a silent one, which is the same defect with better manners.

**Some entry points already do this projection for you, and knowing which is the whole rule.**
`InvokeObservable` composes `source(ct).LastAsync().ObserveCompletion(report, ct)`, and
`ObserveCompletion` cancels its task on that token — so a reactive-SDK leaf is safe however its
lambda treats `ct`. (`OctokitGitHubRepoClient` no longer has such leaves: since it moved off
Octokit onto a plain `HttpClient` it calls `Invoke`, and every request hands `ct` to
`HttpClient.SendAsync` and to the body read.) `InvokeStream` (and `RunStream`,
which forwards to it) enumerates as `source(ct).WithCancellation(ct)`, handing the token to the
enumerator itself. **`Invoke` has no projection, and `IoPoolExtensions.Run` composes straight
onto it**, so those two are where a discarded token is unrecoverable. **`InvokeBlocking` and
`RunBlocking` have no projection either** (next section): the work IS the call. Those four are what
`PooledLeafObservesItsTokenGuard` scans. It holds `src/` at zero for a lambda that never references
its own token parameter, asserts its detector in both directions, and asserts its own denominator:
a zero over no sites scanned is not a reading.

Its first version matched `Invoke` and `Run` only, so all 53 lambda `InvokeBlocking` leaves in
`src/` were outside it. Three of those were the leaves teardown reports had actually named (#2480,
#7049, and the assembly-cache sweep). The widened guard has one sanctioned exemption, for blocking
leaves only. A blocking leaf that is ONE call (a read of one small file, one assembly load, a parse
of bytes already in memory) has no step at which to check a token. It declares that at the call
site with a line comment `// atomic-blocking-leaf: <why it has no step boundary>`, on the call's
own line or in the comment block directly above it. The guard checks each declaration:

- It is refused on an async `Invoke`/`Run` leaf. That leaf can always pass the token or project it.
- It needs a reason of at least 20 characters.
- A declaration that excuses nothing is STALE and red. That covers a leaf that observes its token
  now, and a comment that no longer sits next to its call.

There is no allow file. A declaration sits where a reviewer reads the call, and its truth (is this
really one call?) is the reviewer's question. The triage of the 53 sites: every leaf that walked or
looped (a directory enumeration, a loop of probes, reads or writes, a copy tree, a reference set
over N assemblies, a staged module swap) now takes the token and checks it between steps. The
rest carry a declaration that names the single call.

🚨 **And it states what it cannot see.** It is a LEXICAL scan of the LAMBDA form, so a leaf passed as
a METHOD GROUP or a delegate variable — `_httpPool.Invoke(ReadIndex)`, `pool.Invoke(io)` — is
outside it by construction, because deciding those means resolving the callee's body. That boundary
is pinned by a test rather than left to a comment (a comment cannot fail), and a non-lambda argument
is deliberately not failed: the sites using that form are correct today, and turning a correct form
red to protect a lexical scan is the wrong trade. Real coverage for it is a call-graph pass or a
Roslyn analyzer, not a wider regex.

### 🚨 A blocking leaf that WALKS checks its token between steps

`InvokeBlocking` (and `RunBlocking`) holds no gate permit — and that was once written here as if it
put blocking leaves outside the drain. It does not: `Drain()` joins blocking leaves on their own
`_blockingIdle` signal under the same budget, so a blocking leaf that never looks at its token holds
the silo's teardown join exactly as an `Invoke` leaf does. There is no projection to rescue it
either — the work IS the synchronous call, so the only thing that can end it early is the work
itself noticing the cancel.

This is the leaf #2480 turned out to be. Its 18 anonymous occurrences became, once #4921 made the
report name what did not unwind:

```text
IoPoolSiloTeardown: pooled I/O did not finish within 00:00:30 — … Did NOT report:
prebuilt:files=1 [MeshWeaver.Hosting.ShippedPrebuiltBundles+<>c__DisplayClass24_0.<SeedBundles>b__8].
```

`<SeedBundles>b__8` was `pool.InvokeBlocking(_ => enumerateBundles())` — a `Func<List<string>>`
that walks the published bundle share one network round-trip per pointer, seal and archive, with
the pool's token discarded at the call site. The fix hands the enumerator the token
(`Func<CancellationToken, List<string>>`, passed to the pool as-is so no lambda sits between them
to drop it) and the walks — `ShippedPrebuiltBundles.CompletePublishedBundlesOf`, its fallback over
other identities, `ImageBundlesOf`, and `PrebuiltBundleInventory.Read` — check it before every
step. The token parameter on `CompletePublishedBundlesOf` is REQUIRED, not defaulted: a defaulted
token is how a caller drops it without writing anything. A cancelled walk surfaces as
`OperationCanceledException` and is reported as the pool ending the pass, never as "seeding failed"
or "the shelf is unreadable" — the read did not fail, the process is stopping.

`SealedBundleFloorCache.Observe` follows the same contract (#5719): the filesystem pool's
worker token reaches the floor read, directory listings check it while materializing (before
sorting), and each publication and cache-pruning step checks it. Cancellation escapes as
`OperationCanceledException`. The publication-pointer resolver also checks between its existence,
pointer-file and generation probes, so those reads cannot continue as a fallback after cancellation.
Cancellation is never converted into an unreadable-store verdict or used
to prune entries from a walk that did not finish. The existing synchronous `Read(root, logger)`
surface remains available for callers with no worker token; pooled callers use the overload
whose token is required.

`PrebuiltBundleStore.Sweep` — the prebuilt-bundle retention pass — was the third walk written to
the #2480 shape (#7049): `pool.InvokeBlocking(_ => SweepCore(…))`, named at teardown as
`FileSystem=1 [MeshWeaver.Hosting.PrebuiltBundleStore+<>c__DisplayClass7_0.<Sweep>b__0]`. The pass
stats every file of every identity on the share and, where collection is armed, removes its plan
one directory at a time; none of those steps looked at the token. `Sweep` now hands the pool's
token to `SweepCore`, whose token parameter is REQUIRED (as is `Scan`'s). Every round trip to the
share is a step boundary:

- **Listings.** Each listing (identities, sources, generations, markers, surfaces) is materialized
  by `ShippedPrebuiltBundles.OrdinalListing`, which checks the token per entry before sorting. It is
  never `Enumerate….OrderBy(…)`, whose sort drains the whole listing before any check. The
  per-identity file walk goes one directory at a time, checking the token before each directory.
  It is never `EnumerateFiles(…, AllDirectories)`, which crosses a subtree of empty directories
  inside one `MoveNext()` without reaching a per-file check.
- **Pointer.** The publication pointer is resolved under the token, in the scan and in the
  removal.
- **Seal.** The archive-existence probes check the token between them.
- **Removal.** The token is checked between source unseals and before the recursive removal.

A cancel propagates `OperationCanceledException`. The broad "unreadable seal" and "could not list
generations" catches exclude it, so it never becomes "store could not be read" or an aborted-pass
ledger entry. A cancel during collection appends what the pass DID remove to the ledger and then
throws. A cancelled removal is never counted as a failed one. The hosted service's `GuardedPass`
reports a cancelled pass separately from a faulted one, so an interrupted pass cannot also log
`FAULTED … nothing was collected`.

A cancel changes how much of the plan one pass gets through, never what the plan collects:
whatever was not reached is re-planned by the next pass. Pinned by `RetentionSweepUnwindsOnTheDrainTest`:

- The armed pass is parked inside a removal and the pool is drained. The test requires residual 0
  with the rest of the plan untouched. Run against the pre-fix leaf, it measured residual 1.
- A `BundleShareIo` that cancels inside one chosen round trip (the root listing, a generation
  listing, an empty subtree, a pointer probe, a seal probe, or a pointer resolution during removal) must see no
  further IO call.
- The guarded pass must report a drained pass as cancelled, never as faulted.

`AssemblyCacheGenerations.Sweep`, the assembly-cache retention pass, was the fourth walk with this
shape: `pool.InvokeBlocking(_ => SweepCore(…))`, listing every per-NodeType directory and claim file
of the cache and, where collection is armed, deleting its plan one file at a time. It is fixed the
same way. `SweepCore`, `Scan` and `ReadClaims` take a REQUIRED token. It is checked per directory
and per file of the listing, per claim, and before each delete. A cancel during the walk propagates
and is never reported as "cache could not be read". A cancel during collection logs one
`pass outcome — INTERRUPTED` line carrying what the pass did delete, and then throws. The hosted
service reports a cancelled pass apart from a faulted one. Pinned by
`AssemblyCacheSweepUnwindsOnTheDrainTest`, which parks the armed pass inside its first delete and
drains the pool. The test requires residual 0 and the rest of the plan still on disk. Run against
the pre-fix leaf (the pool's token not handed to `SweepCore`), it measured residual 1.

The distinction the guard cannot draw lexically, and a reviewer must: a blocking leaf that is **one
short syscall** (`_ => File.ReadAllText(path)`) has no step at which to look and is correct as it
stands; a blocking leaf that **walks** — a directory tree, a list of archives, a sweep — takes the
token and checks it per step. What that does NOT cover, stated so it is not over-read: a single
syscall that itself stalls past the budget (a hung SMB mount) cannot be interrupted from managed
code at all, and would still be named by the teardown report — as a different finding about the
mount, not about the leaf.

---

## Scope — storage and Postgres are pooled too

Earlier guidance carved storage and Postgres out of the pool and left them on plain `Observable.FromAsync`. **That carve-out is rescinded — there is no exemption.** `FromAsync` is never tolerated (see the absolute rule above), so storage / file-system / Postgres leaves go through `IIoPool` like everything else.

**Per-SCHEMA write lanes under a per-provider write budget (MeshWeaver#7464).** The Postgres partitioned backend now runs every node write on its schema's own write lane — one write at a time, so a partition's writes stay ordered — and each write takes a slot of the provider's `pg-write:{provider}` budget (16) from inside that lane. The lanes are core `SerialWriteLane`s, obtained from the mesh-scoped registry with `IoPoolRegistry.GetSerialLane("pg:{provider}:{schema}", budget)` — every adapter of one schema shares that schema's lane — and they are serial queues, not pools: every `IoPool` parks a canceller OS thread for its lifetime, and an instance has hundreds of partition schemas. A lane holds a write until its leaf has unwound, answers every write it will not run (a disposed lane, a mesh teardown) instead of dropping it, and runs each write under its own caller's identity. The registry reports the lanes (`SerialLaneSnapshot`) to the delete no-progress watchdog's queue credit, so a delete queued behind a write of another kind is credited for waiting its turn — see [Recursive Delete Drain](../RecursiveDeleteDrain). Before, every write of the process shared ONE cap-1 `pg:Postgres` lane, so a write waiting on a database-wide advisory lock — the grant-rule membership lock that a partition-root, `GrantRule`, `Group`, `GroupMembership` or `Role` row takes, or the global permission-rebuild lock — held back every write of the silo, in every partition, until their verdicts expired at stage `write`. The budget is what keeps the split from turning a lock storm into connection-pool exhaustion: 16 reads + 16 writes stay under the portal's `MaxPoolSize` of 50. The text below describes the provider-wide shape the split replaced; it still applies to the stores that keep the provider-wide `pg:Postgres` name (event log, instance store).

**Per-PROVIDER pools: a WRITE gate of 1 and a READ gate of 16, and the split is not optional.** The Postgres backend's **writes** run on `pg:{provider}`, capped at **1**; its **reads** run on `pg-read:{provider}`, capped at `IoPoolOptions.PostgresRead` (16). Both names are the PROVIDER's (`pg:Postgres`, `pg-read:Postgres`) — `PostgreSqlPartitionStorageProvider` resolves each once from `Name`, and `PostgreSqlPathRoutingAdapter` hands the same pair to every per-schema adapter it materialises. So these are two process-wide gates, not one pair per schema, and the 16 + 1 below is the aggregate. The naming + caps live in `IoPoolNames.PostgresAdapterPrefix` / `IoPoolOptions.MaxConcurrencyFor`.

> 🚨 **Read the pairing correctly.** Only a *dedicated* single-connection data source makes "the gate and the driver pool are the same size" literally true — `PostgreSqlChunkedContentVectorStore` is the one place that holds (`MaxPoolSize=1` alongside its cap-1 `pg:vector` pool). The **partitioned** provider deliberately does the opposite: every per-schema adapter shares ONE `NpgsqlDataSource` (`MaxPoolSize=50` in the portal), because minting a data source per (schema, table) leaked a pool per hub and exhausted the server. There the two caps are a *budget*, not an identity — 16 reads + 1 write = 17 concurrent connections, comfortably under 50. That budget only holds if **both** pools are actually wired and each operation is filed on the right one.

### What the caps actually cost, measured

The queue-wait distribution was read for the first time on **2026-09-16**, on the control instance,
after 828 minutes of uptime:

| pool | cap | admissions | mean wait | max wait | ≥ 1 s | ≥ 10 s |
|---|---:|---:|---:|---:|---:|---:|
| `pg:Postgres` (write) | 1 | 2,786 | 6.5 ms | 205 ms | 0 | 0 |
| `pg-read:Postgres` (read) | 16 | 31,897,169 | 342 ms | 1,661 ms | 48,122 | 0 |

🚨 **The cap-1 write gate is not the constraint; the cap-16 read gate is the one that queues.** The
write pool served 3.4 admissions a minute and never made anything wait a full second. The read pool
served 38,500 a minute and puts **77% of them in the [100 ms, 1 s) bucket** — it queues routinely.
That is the reverse of where a year of reasoning about these caps was aimed
([the recursive-delete drain](/Doc/Architecture/RecursiveDeleteDrain)), and it is why the reading had to be taken
rather than argued.

**Neither number moves on this.** The write pool has no queueing to relieve. The read pool's
queueing has no diagnosis: `InvokeStream` holds one slot for an entire enumeration, so a long-held
slot and a too-small cap produce the same mean and are different problems — and the caps are a
connection budget, so spending the headroom needs a cause, not a symptom. Denominator: ONE portal,
ONE pod, ONE process lifetime, and not the portal where the delete timeouts were logged.

**How to take the reading.** `IoPoolRegistry.Snapshot()` enumerates the pools that EXIST — name,
cap, in-flight, queue depth, distribution — and mints none. 🚨 Never read a pool by resolving it:
`Get` is a resolver and answers an unknown name by CREATING that pool, which then reports itself,
brand new, as idle. `IoPoolQueueReport.Describe` is the formatter that keeps "not measured",
"measured, nothing queued" and "these pools had work queued" as three different sentences.

**Both halves have to be wired, and reads must not be filed on the write pool.** This is not a style point — it was issues #1310/#1312/#1313/#1316. The Postgres backend resolved its cap-1 `pg:Postgres` pool, used it for provisioning, and then never passed `ioPool:` to the adapters that perform every actual write, so each per-schema adapter fell back to `IoPool.Unbounded`. Compounding it, eight read-shaped operations (`Read`, `ReadMany`, `Exists`, `FindBestPrefixMatch`, `ResolvePath`, `GetPartitionObjects`, `GetPartitionMaxTimestamp`, `ListPartitionSubPaths`) were filed on that write pool rather than the read pool. Net effect: the hottest read path in the portal — per-node-hub activation seeds, URL resolution, write-guard probes, the per-path read fan-out inside `StorageAdapterMeshQueryProvider` — ran with **no bound at all** against a 50-connection data source, and the public instance duly reported *"the connection pool has been exhausted (currently 50)"*. Keeping reads off the cap-1 pool is also what makes that pool safe: a read issued from inside a write would otherwise be a same-pool re-entry on a cap-1 gate, the one documented way to deadlock an `IIoPool`. `PartitionAdapterIoPoolWiringTests` pins both the wiring and the read/write filing.

The cost concern that originally justified the carve-out (a `SubscribeOn` hop on every hot read under a constrained CI ThreadPool) is real — the answer is to size the per-adapter pools correctly, **not** to fall back to bare `FromAsync`. The migration is finished: every query/storage leaf is pooled (see "The sweep is complete" below), and new code (e.g. `PostgreSqlPartitionStorageProvider.EnsurePartitionProvisioned`) is pooled from day one.

---

## Edge cases — the review checklist

These four properties must hold for every leaf that uses `IIoPool`:

- **Pool the leaf, never the orchestration.** `IIoPool` is injected into leaf adapters only. Orchestration layers (`PersistenceService` fan-out, version-writing decorator, query providers, `MeshQuery`) compose adapter observables and hold **no** slot — a fan-out of N reads acquires N leaf slots and never nests behind a held one. Per-resource pools mean a FileSystem leaf never blocks on a Blob leaf while holding a FileSystem slot. **Never let an `IIoPool` call resolve an observable that itself acquires the same pool** — that is the one way to deadlock it.

- **Cancellation and release.** Every shape releases its slot in a `finally`. `WaitAsync(ct)` makes acquisition itself cancellable — a dispose before the slot is granted throws before the in-flight increment, so no slot leaks. The subscription's `ct` flows into the leaf, so file/blob calls cancel on unsubscribe.

- **Disposal.** `IoPoolRegistry` disposes each `IoPool`, which disposes its `SemaphoreSlim`. The limited-concurrency scheduler's threads are background threads that exit when its queue is empty — nothing to dispose.

- **No sync-context capture.** `.SubscribeOn(TaskPoolScheduler.Default)` + `.ConfigureAwait(false)` everywhere; `InvokeBlocking` dispatches via the scheduler-bound `TaskFactory`, never `TaskScheduler.Current`. Safe even when `Subscribe` is called inside a grain handler.

- **🚨 The pool carries NO `AccessContext` — it is an identity hole, by design.** `.SubscribeOn(TaskPoolScheduler.Default)` re-runs the whole subscribe (gate wait + the leaf's synchronous prologue + every `ConfigureAwait(false)` continuation) on a bare ThreadPool worker. That worker has **no `AsyncLocal` baton** — `AccessService.Context` reads as null/whatever the pool thread last held, NOT the originating user. The pool is the *threading* primitive (get IO off the action-block thread, bounded); it is deliberately **not** an *identity* primitive. Contrast the mesh write/read primitives (`MeshNodeStreamCache.Update` / `GetMeshNodeStream` / `GetQuery`), which wrap the cold pipeline in `CarryAccessContext(accessService)` — capturing the caller's identity synchronously on the caller's thread and re-stamping `AsyncLocal` on each emission. **So: never read or write a *mesh node* from inside an `IIoPool` leaf and expect RLS to see the user** — the leaf runs identity-less. Genuine external IO (subprocess, HTTP, blob) doesn't touch `AccessService.Context` and is fine. If a pooled leaf genuinely must do an authorized mesh operation, capture the identity *before* the pool boundary and pass it explicitly, or — far better — do the mesh read/write through `GetQuery` / `GetMeshNodeStream` (which carry the baton) and keep only the non-mesh IO in the pool. This is why the Copilot model catalog moved off `ioPool.Run(... ListModelsAsync ...)` and onto `workspace.GetQuery(...)`: the picker is per-user, and only the GetQuery path stamps the subscriber's identity.

---

## Disposal is reactive — `Dispose()` fires, the mesh drains

There is **no `DisposeAsync()` and no `IAsyncDisposable`** anywhere — not in the public API, not on
any hub or resource. The whole shape is deleted. An `await DisposeAsync()` inside hub-reachable code
(or a shared-scheduler fixture) captures `TaskScheduler.Current` and queues its continuation back onto
the very turn that is tearing down → the turn never drains → deadlock. Disposal is synchronous +
reactive instead:

- **`Dispose()` (`IDisposable`) fires and returns.** It does the synchronous unregister
  (e.g. `IRoutingService.RegisterStream` returns a synchronous unregister handle) or *kicks off*
  reactive teardown — it never blocks on it. `IDisposable` is the only disposal interface a hub
  or resource implements.
- **Asynchronous teardown is observed through `IObservable<Unit> DisposalCompleted`** (the shape
  `IMessageHub` uses), not awaited. `Dispose()` triggers it; completion is a reactive emission.
- **Someone has to subscribe.** `DisposalCompleted` is cold — with no subscriber the completion is
  never observed. That subscriber is the **mesh teardown**, never the individual hub or call site:
  the mesh's disposal merges its hubs'/resources' `DisposalCompleted` and waits for them all to emit
  before it completes. Hub-reachable code only *exposes* `DisposalCompleted`; it never subscribes to
  or drains its own.
- **Let them all finish.** When the teardown owns several reactive completions, drain them together so
  they all emit before it returns — never an awaited loop that serialises (and can deadlock on) each one.

### 🚨 The mesh teardown drains THREE things, not one

`DisposalCompleted` is **necessary but NOT sufficient**. It drains the hub's action blocks and
in-flight message round-trips — but **I/O offloaded through `IIoPool` runs on the ThreadPool,
independent of the action block, and `DisposalCompleted` knows nothing about it.** If the teardown
disposes the service scope after `DisposalCompleted` but while an `IIoPool` operation (or any other
async cleanup) is still in flight, that continuation resolves a service from the dead service scope and
throws `ObjectDisposedException: …LifetimeScope… has already been disposed` — unobserved, it surfaces
as an xUnit **"catastrophic failure"** that aborts the whole run.

So the mesh teardown awaits **all three**, in order, before the scope is disposed:

1. `IMessageHub.DisposalCompleted` — action blocks + message round-trips. (Resources enqueue their
   async cleanup onto the `AsyncDisposeQueue` during this synchronous-`Dispose()` phase — `Dispose()`
   must never block, so async cleanup is *queued*, not run inline.)
2. `IoPoolRegistry.DrainAll()` — offloaded ThreadPool I/O. **GRACE, then CANCEL + JOIN — never wait
   alone, never cancel first.** The drain first lets every in-flight leaf finish on its own: it waits
   while anything is still outstanding, under `IoPoolOptions.DrainGrace` (8 s) per step, and every
   *completion* restarts the clock — so a leaf that is going to finish is never cancelled (a write
   that would have landed in 50 ms lands), and a leaf that reaches the gate while the drain is
   running extends it rather than consuming someone else's grace (see [the admission count says
   OUTSTANDING, never PROGRESS](#-the-admission-count-says-outstanding-never-progress--the-grace-needs-a-second-counter)).
   🚨 The grace is deliberately **not** the gate: re-acquiring permits here would compete with the
   queued leaves for them, steal their turn and then cancel them at the gate — the very outcome it
   exists to prevent. Only a leaf that outlives a whole grace with the pool making no further
   progress is *wedged*: its call site is captured, and then the pool cancels. 🚨 Do *not*
   use the wait-only `WhenDrained(timeout)` in place of that cancel: a live change-feed leaf never
   completes on its own, so a polled wait times out and lets the scope dispose *while the leaf is
   still running* — its ThreadPool thread then dereferences a collectible node ALC's freed metadata
   after unload, a native use-after-unload **SIGSEGV**. `DrainAll()` cancels so the stream leaves and
   the wedged leaves stop, then joins, and returns the count it had to leak — and, separately, the
   leaves it had to cancel (`IoPool.LeavesCancelledAfterGrace` / `CancelledLeafSites`), which the
   teardown logs at **Error** because that work did not finish
   ([Teardown Layers](/Doc/Architecture/TeardownLayers)).
   🚨 **The cancel runs on its own thread, never on the joining one.**
   `CancellationTokenSource.Cancel()` executes every registered callback *synchronously on the
   caller*, and this token's callbacks are not bookkeeping: `SubscribeThroughPool` registers one per
   live pooled subscription that tears it down (until #7968 that included the subscriber's whole
   downstream teardown; it now runs no consumer code), and every gated
   leaf links its subscriber token to the pool's, so cancelling also resumes each leaf's gate wait
   into its observer. Cancelling inline therefore ran arbitrary application teardown on the
   MESH TEARDOWN thread with no budget over it — the drain timeout covers only the gate join that
   comes *after* — so one clean-up leg that would not finish parked teardown silently and forever
   (#2394: a whole test assembly killed at its 8 min cap with no test named). `IoPool` now issues the
   cancel on a dedicated thread and joins it **first**, ahead of the gate join and under the same
   budget, because the gate join's meaning depends on the cancel having landed ("once the pool token
   is cancelled, no NEW leaf can take a permit"); a cancel that does not finish inside the budget is
   added to the residual. `Dispose()` issues it the same way and never joins — its wait lives on
   `Disposed`.
3. `AsyncDisposeQueue.DrainAsync(timeout)` — the queued async cleanup. A TPL `ActionBlock` drains it;
   `DrainAsync` `Complete()`s the block and awaits the remainder (bounded), so it converges even under
   continuous influx — a *version-target* wait would not (the queue is a message stream / endless
   messages). `DrainedVersion` advances once per item, the test hook.

### 🚨 A residual with NO site is the CANCEL join — and a subscriber can park it

`IoPool.Drain()` reports three things under one number: gate permits it could not re-acquire, blocking
leaves still running, and a **cancel that did not return**. The first two always name a site (every
leaf registers one on entry); the third is not a leaf and had none. So a trace that read

```
DISPOSE_IOPOOL_DRAIN_DONE elapsed=30016ms leakedIoLeaves=1 pools=[Query=1]
```

— `Query=1` with nothing in brackets — meant exactly one thing, **`_poolCts.Cancel()` on the Query pool
never returned**, and nothing on the page said so. It now reads
`Query=1 [IoPool: the pool token's cancel had not returned when the join expired — …]`.

**The same cancel on the silo path read `Query=0` (#7277).** The silo stop does not call `Drain()`; it
calls `IoPoolRegistry.Dispose()`, which hands the cancel to the canceller thread and puts the wait on
`Disposed`. The label above used to be set only by `Drain()`'s own join on the cancel, so on this path a
parked cancel left NO leaf in flight, NO label, and a count read off `CurrentInFlight`:
`IoPoolSiloTeardown: … Did NOT report: Query=0.` — three production occurrences, on two instances,
that named nothing. The residual now asks whether the cancel is STILL RUNNING, on either path: the count
includes it (`Query=1`), the site names it, and the canceller is reported as a synchronous leaf on the
`IoPool-cancel` thread, so the silo report's one-dump stack capture (`IoPoolSiloTeardown.ReportBlockedStacks`)
prints the teardown callback it is parked in at the top of that thread.
When neither a leaf nor the cancel is outstanding and disposal still has not completed, the residual
says which of the two remaining holds it is: an admission region still open, or blocking-lane threads
not yet out of their loops. A residual is never an anonymous zero. Pinned by
`IoPoolSiloTeardownTest.WhenTheJoinExpiresOverAParkedCancel_TheReportNamesTheCancelAndTheFrameItIsParkedIn`.

**An open region with no leaf was a SUBSCRIBER holding a finished leaf's delivery (#8791).**
`InvokeBlocking`'s continuation hands the result (or the terminal) to the subscriber while it still
holds the leaf's admission region — on purpose, so a delivery happens strictly before `Disposed`
fires — but the work's ledger entry is retired in the delegate's `finally`, before that delivery. A
subscriber whose `OnNext` blocked (a lock, a synchronous wait) therefore held the pool's `Disposed`
with nothing in the ledger, and the silo join could only say
`FileSystem=0 [IoPool: no leaf and no cancel is in flight, yet 1 admission region(s) are still open …]`
— three production occurrences (2026-12-06 and 2026-12-08, two instances, each a pod stop during a
roll, each the full 30 s budget). The delivery is now its own SYNCHRONOUS ledger entry on the
delivering thread, reported as the work's site followed by `→ delivering its result or terminal to the subscriber`,
so the expiry names the operation and the stack capture prints the subscriber's blocking frame — the
code to fix. The expiry stays an Error: the silo really does release over a thread still running
subscriber code. Pinned by
`IoPoolSiloTeardownTest.WhenASubscriberBlocksOnAFinishedLeafsResult_TheReportNamesTheDelivery`, which
reproduces the production report byte for byte without the fix.

**The first subscriber that report named: blocking file I/O inline in a `Select` (#8791, 2026-12-09).**
The next occurrence (public instance, 03:05Z, the full 30 s) named
`ModuleLandingService.GetActivation → delivering its result or terminal to the subscriber`, and the
dump's top frames were `File.ReadAllText` ← `SealedPublicationIndex.ReadMarker` ← `ReleasesOf` ←
`NewerLineThan` ← `GitHubWebhookProcessor.MatchingSyncTargets`: the webhook fan-out read the
publication seal — a marker walk on the bundle share — inline in a `Select`, on whichever thread
delivered the config query, with no cancellation token. It now reads the seal on its own cancellable
`FileSystem` leaf (`InvokeBlocking`), as the activity path already did. The lesson is general: **a
`Select`/`Do`/`Subscribe` body never performs blocking I/O** — it runs on the delivering thread, which
may be inside another leaf's admission region, where the pool's cancel cannot reach it. Pinned by
`WebhookSealReadRunsOnThePoolTest`.

**What parked a cancel — before #7968.** Cancelling the pool token runs, inline on the `IoPool-cancel`
thread, one callback per live `SubscribeThroughPool` subscription. Until #7968 that callback was
`inner.Dispose(); observer.OnCompleted();` — the subscription's whole downstream teardown — and the
rest of this section is the first deadlock that shape produced. Since #7968 the callback runs no
consumer code at all (see [the drain runs no consumer code](#-the-drain-runs-no-consumer-code--a-still-attached-subscription-is-an-unowned-leak)),
so what can still park a cancel is only the pool's own teardown of a source. Two facts about the
libraries underneath turned a race into a deadlock:

1. **`CancellationTokenRegistration.Dispose()` blocks until a callback executing on another thread has
   finished** (`WaitForCallbackIfNecessary`; only the callback's own thread is exempt).
   `Unregister()` never waits.
2. **Rx operators forward from their timers under their gate.** `Throttle.Propagate` runs
   `ForwardOnNext` inside `lock (_gate)`, and `Throttle.OnCompleted` takes the same gate; `Take(1)`
   completes and **disposes upstream synchronously** — still inside that gate.

So a consumer shaped `Query(...).Throttle(1 s).Take(1)` whose timer fires as the drain cancels holds
the operator gate while its upstream disposal waits in `Dispose()` for the drain callback, and the
drain callback waits in `Throttle.OnCompleted` for the operator gate. Two locks, two threads, no exit.
The drain reports the cancel residual after its budget, RSS is flat the whole time (parked, not
computing), and the two threads stay deadlocked for the life of the process.

**The occurrence.** `MeshNodeLanguageServiceTest` went DIRTY at teardown on 2026-08-28 (#2578,
#2616), 08-30 (twice), and 09-03 (Plugins #1260 attempt 1, shard 3) — always the same shape: the test
body PASSES in ~1 s (1018 ms / 1044 ms in the two traces that survived), the drain then spends its
whole 30 s, and the residual is `Query=1` with no site. The consumer is `CompletionUsageIndex.EnsureFresh()`,
whose `Throttle(1 s)` lands on exactly those ~1 s bodies; a faster machine ends the test before the
timer fires, which is why twenty local runs never reproduced it. #2598 fixed a different leaf (the
first-in-process script-reference build, on the Compile pool) on the strength of the same anonymous
`1`; the failure recurred unchanged four hours later.

**The rules this leaves behind:**

- **Never put a raw `CancellationTokenRegistration` where a subscriber disposes it.** The
  subscription's disposable unregisters (`drainReg.Unregister()`); the drain callback stays exactly-once
  through its latch and completes on its own. More generally: **never dispose a registration from a
  thread that may hold a lock the callback needs** — in Rx that is every operator gate.
- **A request-scoped subscription needs an OWNER.** `EnsureFresh()`'s query used to be fire-and-forget
  with a 30 s `Timeout` — a second, unowned 30 s budget coinciding with the drain's. It is held in a
  `SerialDisposable` and disposed with the hub (`hub.RegisterForDisposal(...)`, which runs in
  `DisposeImpl` — strictly before `DisposalCompleted`, hence before `DrainAll()`); the same for the
  completion memory store's debounced save. Three lifetimes exist for any deferred work — the
  **caller's** (`WaitAsync(ct)`), the **owner's** (the hub or service that started it), and **never**
  (a process-wide memo) — and "no caller cancels this" must not silently become "nothing ever does".
- **Read a residual by its site.** A bracketed site is a leaf; no site is the cancel join, now
  labelled. `Query=1` and `Compile=1` are different bugs, and so are `Query=1 [MeshQuery…]` and
  `Query=1 [IoPool.Drain: the pool token's cancel did not return…]`.
- **Read a leaf's AGE, OPENER and THREAD too.** Each leaf entry reads
  `{site} — in flight N s, opened by X, started on thread T`, oldest first (the number always
  formatted invariantly). The age tells a leaf that hung
  long before the stop (N far above the drain budget) from one that was slow to unwind during it;
  the thread is the one the leaf STARTED on — for a synchronous leaf (a blocking leaf, a pooled
  subscribe) the one a dump shows it parked on, while an async leaf may have resumed elsewhere after
  an await. The opener is captured only while
  `IoPoolOptions.CaptureLeafOpeners` is on — a stack read on the caller's thread at submission,
  measured at ~6 µs against ~0.08 µs for the rest of a leaf's bookkeeping, so it is a diagnostic
  switch and off by default; off, it reads `(not captured — IoPoolOptions.CaptureLeafOpeners is off)`.
  Turn it on when the site is shared by many callers, as the `MeshQuery` fan-out type every query
  subscribes through is (MeshWeaver#7277). Pinned by `IoPoolResidualAgeAndOpenerTest`.
- **Read a SYNCHRONOUS leaf's STACK.** When the silo join expires (`IoPoolSiloTeardown`), every
  synchronous leaf still in flight — a blocking leaf, or a `SubscribeThroughPool` subscribe, which
  holds its thread until it returns and takes no token — gets ONE Warning beside the expiry Error:
  `the {Pool} leaf {Site} still holds managed thread {T} after the join expired`, followed by that
  thread's managed stack, blocking frame on top (at most 40 frames). The stacks are read once per stop
  from one `Normal` minidump of the process, written by the runtime's own dump writer over its
  diagnostic port (the `createdump` behind `DOTNET_DbgEnableMiniDump`) and read back with ClrMD; the
  file goes to the temp directory and is deleted once read. The capture runs on its own thread,
  bounded by 20 s, and only on the expiry path; one that fails or runs late says so per leaf, naming
  the thread, so `AnalyzeDump` (`clrstack`) on a crash dump of the pod is the fallback. The runtime's
  data-access library (DAC) that ClrMD loads is pinned for the life of the process, because unloading
  it crashes any thread that ran it when that thread exits. ClrMD is handed that pinned DAC by path.
  A host with no DAC beside its runtime refuses the capture rather than let ClrMD resolve an unpinned
  copy elsewhere. On Linux a `Normal` minidump does not carry the version of `libcoreclr.so`, so
  ClrMD reads the runtime as version `0.0` and its own check refuses the matching DAC
  (`Mismatched dac … expected: 0.0`). There the match is proven by location instead: the dump is of
  this process, so the runtime it names must be loaded from the directory the pinned DAC sits in, and
  any other directory is refused. Where the dump does carry the version, ClrMD's own check stands.
  A thread that is RUNNING, not waiting, can be inside a native leaf that records no transition frame: a
  runtime helper (`Thread.SpinWait`) or a call that skips the GC transition (a clock read). The runtime's
  stack walk cannot leave such a leaf, and the report then read `at DebuggerU2MCatchHandlerFrame` and named
  no method (24 of 24 captures of two such threads on Linux arm64). The registers and the stack memory are
  in the same dump, so where the walk names no managed method the frames are read from the thread's frame
  pointers. The dump also lacks the runtime's record of a compiled method its own writer did not walk
  through, so a return address the dump cannot name is looked up in the running process's memory, through
  the same pinned DAC and with nothing suspended (`LiveMethodNames`). Such a stack carries a line saying
  it was read this way: native frames are left out, and the innermost managed caller can be missing. When
  that fails too, the report says no managed method could be read. Pinned by `RunningThreadStackTest`.
  A thread that EXITS while the dump is taken voids that dump, never the capture: on Linux createdump
  lists the process's threads, attaches to each and then reads each one's `/proc/<tid>/status`, and a
  thread that was already exiting when it attached is gone by then — createdump then fails the WHOLE
  dump (`GetStatus fopen(/proc/<tid>/status) FAILED No such file or directory`), which on a CI shard
  cost a parked canceller its stack (#7802). createdump cannot be told to skip a thread, so a dump
  that failed for exactly that reason — some thread other than the process vanished mid-dump — is
  taken again (at most three dumps); the thread that exited is no longer listed by the next one. Any
  other failure is the capture's answer at once, and when every dump is voided the error names each
  attempt's reason. Pinned by `BlockedThreadStacksThreadExitTest`.
  The line that failed the dump can be CUT OFF the error: the runtime hands back at most 1023
  characters of createdump's error text, and createdump first writes one tolerated
  `Problem suspending thread: ptrace(ATTACH, <tid>) FAILED No such process (3)` line per thread that
  was gone before its attach. With a silo's threads stopping, a dozen of those pushed the fatal line
  past the cut, the error named nothing but exited threads, and the capture threw it from its first
  attempt (core #8409's shard 4, `ThreadPoolWorkerStacksTest`). An error made up ONLY of such lines for
  threads other than the process (its last line possibly cut) is therefore the same race and the dump
  is taken again; an error carrying any other line is classified by that line.
  "Written" is read off the FILE, never off the call: the runtime reports a dump writer that died on a
  SIGNAL as a success (coreclr's `PROCCreateCrashDump` answers `!WIFEXITED(status) ||
  WEXITSTATUS(status) == 0`), so a `createdump` killed mid-dump makes `WriteDump` return normally over
  no file, or over a file cut short. On a CI shard (core #8355) `createdump` printed `Gathering state for
  process …` and nothing after it — not the `Target process is alive` line every one of its own exits
  prints — and the capture then failed as ClrMD's `FileNotFoundException`. After every write the file
  is therefore checked against its own headers (the ELF core's program headers on Linux, read through
  section 0 when there are more than `e_phnum` holds; the Mach-O core's segments on macOS): a missing
  or truncated dump is a named failure of the capture and nothing is read from it. WHAT killed the
  writer on that shard is not known — the runtime discards the signal. Pinned by `DumpWriterDeathTest`
  through the writer seam (no file; a real dump cut short). Never inject the death by killing the real
  `createdump` of the test host: on Linux a ptrace tracer killed mid-dump leaves the SIGSTOP of its
  `PTRACE_ATTACH` to be delivered on detach, so the whole dumped process stops until a SIGCONT — on a CI
  shard that froze the shared xunit host for 7 min 50 s and timed out every test in it (core #8356).
  To NAME the signal on the next red, two instruments exist, both evidence only. The real-dump tests
  build their reader with `logDumpGeneration: true`, so the runtime runs `createdump --diag`, whose step
  lines are flushed to stdout one by one and survive its death; the last line printed is where it died.
  Production readers keep it off (it prints about a thousand lines per dump). And a shard whose host
  exited non-zero prints the runner's kernel log for `createdump`, OOM and segfault lines
  (`Evidence: kernel log of a failed shard` in `dotnet-test.yml`), which names an OOM kill or a crash.
  Measured meanwhile, in a Linux container: the dump's size is dominated by the process's in-memory
  assembly images (300 assemblies loaded from bytes give 193 MB; a bare process 10 MB), `createdump`'s
  own anonymous memory is about the dump's size (523 MB for 540 MB), a Triage dump is no smaller, and
  under a cgroup memory cap the OOM killer took the HOST, not the writer.
  A thread id names a thread, not a leaf: a leaf that returned between the expiry's
  snapshot and the dump has handed its thread back. So each leaf carries its own ticket, which is
  rechecked after the dump. A leaf whose ticket is gone is reported as having returned before its
  stack could be read, and is never given the stack of whatever its thread ran next — whether the
  capture succeeded or failed. An async leaf
  holds no thread, so it gets no stack. Pinned by
  `IoPoolSiloTeardownTest.WhenTheJoinBudgetExpires_ABlockedSubscribeIsReportedWithTheFrameItIsStuckIn`,
  `ALeafThatReturnsBeforeTheDump_IsNotGivenTheStackOfWhatItsThreadRanNext` and
  `ACaptureWithoutTheLocalDac_IsRefusedBeforeAnythingIsDumped`.

Pinned by `IoPoolDrainCancelJoinTest` (deterministic: a `TestScheduler`-driven `Throttle` fired from a
thread the test owns, with the two interleavings the deadlock needs made explicit — since #7968 it pins
that the drain neither enters nor waits on a consumer inside its gate).

### 🚨 The drain runs no consumer code — a still-attached subscription is an UNOWNED LEAK

**The incident (#7968).** A silo stop on a production portal: `IoPoolSiloTeardown: pooled I/O did not
finish within 00:00:30 … Query=1 [IoPool: the pool token's cancel had not returned …]`. The one-dump
stack capture printed the canceller, blocking frame on top:

```
Monitor.Enter_Slowpath
SelectMany`2+ObservableSelector+_.Final()
Sink`2.OnCompleted()                          (×5)
AccessContextCaptureExtensions+RestoringObserver`1.OnCompleted
AutoDetachObserver`1.OnCompleted
IoPool+<>c__DisplayClass…<SubscribeThroughPoolCore>b__2()      ← the drain callback
CancellationTokenSource.ExecuteCallbackHandlers
IoPool.<StartCanceller>b__118_0()
```

The drain callback delivered `OnCompleted` into a consumer of `IMeshService.Query` (`CarryAccessContext`
wraps the pooled query directly), five operators down that completion reached a `SelectMany`, and
`Final()` waited for the operator's gate, which another thread held. This is not the `Throttle` /
`Take(1)` shape above — the registration was already unregistered rather than disposed. It is the same
defect one layer further out: **the pool ran the consumer's code on the pool's thread**, so any lock
the consumer takes is a lock the pool's cancel can wait on. The other thread could not be identified:
every generic argument in the dump reads `System.__Canon` and no application frame sits above the Rx
frames.

**The contract now.** The canceller runs no consumer code, ever:

- **`SubscribeThroughPool`'s drain callback disposes the pool's own resource — its subscription to the
  source — and delivers NOTHING to the observer.** No `OnCompleted`, no `OnError`, no `.Finally`.
- **A subscription still attached when the pool is cancelled is an UNOWNED LEAK.** Every legitimate
  owner disposes its subscriptions before the pool drains: mesh teardown runs `DisposalCompleted` (every
  hub's disposal, which disposes what it registered) before `DrainAll()`, and on a silo the pool stops
  LAST (`ServiceLifecycleStage.First`). So a live subscription at the cancel is one nobody owns. The pool
  records it (`IoPool.UnownedLeaks` / `UnownedLeakSites`, `IoPoolRegistry.UnownedLeaks()`) and the
  teardown logs it at **Error** — `IoPoolDrain: pool 'Query' was cancelled with N subscription(s) still
  attached … Unowned: …` (and `IoPoolSiloTeardown: …` on the silo path).
- **The leak line names the consumer.** Each entry reads `{source site} — subscribed N s when the pool
  was cancelled, opened by {opener}; subscriber chain: AutoDetachObserver → RestoringObserver → … →
  SelectMany._ (Consumer+<>c.<Method>b__4_0) → …`. The chain is read by reflection over the observer
  objects at the moment of the leak — no call into them, no lock — and every delegate held along it is
  named by its method, so a `SelectMany`'s selector or a `Subscribe`'s handler names the consumer even
  when `IoPoolOptions.CaptureLeafOpeners` is off. That is what the incident's dump could not give.
- **A leg cancelled BEFORE its source opened is a refusal, not a leak.** Its setup leaf's gate wait
  throws (or it sees the cancel right after `source.Subscribe` returns) and the error arm delivers
  `OnCompleted` from that pool thread, exactly as every refusal is delivered (#4530). The setup leaf
  publishes "the source is open" with a full fence before reading the pool token, and the drain callback
  reads it after the token is cancelled, so the two hand the case to exactly one producer through the
  shared `terminated` latch.
- **A blocking leaf the cancel finds still QUEUED with a waiting subscriber** is the same case on the
  other entry point. If its continuation runs on the canceller (the task is dequeued and cancelled inside
  the token's callback, and the continuation is `ExecuteSynchronously`), it records a leak and delivers
  nothing. Off the canceller, #4545's terminal stands.

**🚨 A test of either branch must PLACE the cancel, never race it.** Whether a pooled subscription gets
a terminal depends only on whether its source was open when the cancel landed, and a subscribe followed
at once by `Dispose()` leaves that to the ThreadPool: the setup leaf and the canceller thread race, so a
test that subscribes, disposes and then waits for the subscriber's terminal passes when the canceller
wins and times out when the setup leaf opens the source first. `IoPoolDisposeAcquireRaceTest.Disposal_completes_even_with_a_live_SubscribeThroughPool_subscription`
had exactly that shape after the reversal above and timed out on an unrelated pull request. It now waits
until the source is open and the setup leaf has released its slot (`CurrentInFlight == 0`), then
disposes, and asserts what the contract gives: `Disposed` fires with no residual, the source
subscription is torn down, the subscriber receives nothing, and one unowned leak is recorded. The other
branch is placed by parking the setup leaf on `OnSubscribeSetupLeafStarting` until the cancel has
returned (`IoPoolLateDrainRegistrationTest`).

**Who owned the legs #1789 needed terminated.** #1789 (prod 2026-08-17) added the drain's `OnCompleted`
because `RoutingGrain.Dispatch`'s in-flight decrement and `OrderedRouteDispatcher`'s FIFO advance live
in a `.Finally` that never ran when the drain merely disposed a leg. That bookkeeping is now released by
an OWNER. Rx runs `.Finally` on dispose as well as on a terminal, on the disposer's thread:

- `RoutingQuiescence` (the silo-scoped gauge that already tracks every routing leg) **owns** each leg:
  `RoutingGrain.Dispatch`, its NACKs, its refused-reply reports and `OrderedRouteDispatcher`'s ordered
  legs hand their subscription to `RoutingQuiescence.Own` (through a `SingleAssignmentDisposable` created
  before subscribing, so a release that races the subscribe still reaches it).
- `RoutingQuiescenceSiloParticipant` subscribes a second observer at `ServiceLifecycleStage.First + 1`.
  It stops after the routing hold and after every grain has deactivated, so each leg had its whole chance
  to land, and BEFORE `IoPoolSiloTeardown`. It calls `ReleaseOwnedLegs()`, which disposes every leg still
  owned and refuses new ones. A leg offered after the release began gets no handle (`Own` returns
  `null`), so its caller starts no routing work at all and runs the bookkeeping at once. A leg whose
  teardown throws does not stop the release: every leg is attempted and the failures are thrown
  together. It logs a Warning naming the count. `RoutingQuiescence.Dispose()` releases whatever it
  still owns too, so a container torn down without an orderly silo stop (an aborted startup) leaves
  nothing attached.
- `OrderedRouteDispatcher`, once its owner is releasing, starts nothing more: the channel's queued legs
  get their completion callback in a loop (no recursion) and are never handed to a pool that is about to
  be cancelled.
- The grain is not the owner because a `StatelessWorker` is recycled and its legs are not. A host
  without `RoutingQuiescence` leaves its legs unowned, and the pool then names them.

Other consumers already had owners: `LayoutAreaHost` registers its render subscriptions for disposal with
the area, activities are quiesced before teardown (`ActivityTracker`), and a query subscription belongs
to whichever hub or service subscribed it. One that has no owner is now named instead of being silently
completed on the wrong thread.

### 🚨 A mesh-lifetime reader is owned UNTIL THE DRAIN — its service and its hub end too late (#7992)

**The incident.** Once the leak report above shipped, EVERY silo stop on both production portals logged
`IoPoolSiloTeardown: pool 'Query' was cancelled with 7–11 subscription(s) still attached`, naming the same
readers each time: `AccountLockCatalog`, `InstanceSecretCatalog`, `UiContributionCatalog`,
`InstanceAdminRecordCatalog` (both content types), `EventSubscriptionRunner.WatchTriggerNodeType`,
`UserIdentityCache.OpenDirectorySubscription` — and, from MeshWeaver.Plugins, `EaGraphAuth.AddedAccountIds`
and `PluginBundleIndexSources`. Ages up to 10,000 s: subscribed at boot, never released.

**Why "belongs to whichever hub or service subscribed it" was not enough.** Each of those HAD an owner —
a singleton's `Dispose`, or `hub.RegisterForDisposal` on the mesh hub (`UserIdentityCache` did exactly
that). Both owners end AFTER the pools:

- **On a silo**, `IoPoolSiloTeardown` disposes the registry at the silo's stop (`ServiceLifecycleStage.First`).
  The mesh hub is disposed only by `MeshTeardownHostedService` in the host's `StoppedAsync`, and the
  singletons only when the host disposes its container — both strictly later. "The pool stops LAST" is true
  of the SILO's lifecycle, not of the mesh's.
- **In mesh teardown**, `DrainAll()` runs between `DisposalCompleted` and scope disposal, so a singleton's
  `Dispose` again comes after the cancel.

So every reader that lives as long as the mesh was, by construction, still attached at every cancel.

**The contract now.** A service that holds a pooled subscription for the mesh's lifetime hands it to
`hub.OwnUntilIoDrain(subscription, owner)` (`IoPoolRegistry.OwnUntilDrain`) and keeps the returned handle
in its place. Every drain entry point — `Dispose()` (the silo) and `DrainAll()` (mesh teardown) — FIRST
disposes everything so owned, on the drain caller's thread, outside every pool gate, and only then closes
a lane or cancels a pool. That is the owner's release (`.Finally` runs on that thread), not consumer code
on the canceller: the #7968 rule stands. It logs one Information line naming the owners; a dispose that
throws is logged at Error and does not stop the rest. Owned after the release began, a subscription is
disposed at once. A hub with no registry (a bare test mesh) has no pools, and the subscription is returned
as is.

The six core readers above adopt it; the two MeshWeaver.Plugins readers adopt it in their own repository
once this platform build is their floor. A new mesh-lifetime reader that does not is named by the leak
report at the next stop — which is the report working.

**Pinned by** `MeshLifetimeReadsReleasedBeforeThePoolCancelTest` (MeshWeaver.Graph.Test): a real mesh opens
`AccountLockCatalog`, `InstanceSecretCatalog` and `UiContributionCatalog`, plus an UNOWNED control query
the report must name (so its silence about the catalogs proves something), then disposes the registry
while the mesh lives — the silo's order. **Negative control, measured:** with the three consumers'
`OwnUntilIoDrain` reverted, the test fails with the production line verbatim — `pool 'Query' was cancelled
with 5 subscription(s) still attached`. Also `IoPoolOwnUntilDrainTest` (MeshWeaver.Hosting.Test): release
before the cancel on both drains, the `.Finally` on the drain caller's thread, the unowned shape as its
negative control, an early dispose ending the leg once, and a late own disposed at once.

**A circuit-lifetime reader is the same ordering bug one level out.** After the mesh-lifetime readers were
fixed, the stops still named two MeshWeaver.Plugins readers with ages that track a person's session
(170 to 4,700 s) rather than the pod's: the bell's feed (`NotificationFeed.Merge`) and the search
surface's default-scope read (`SearchScopeState.DefaultOf` over `MailSearchScope.IncludedOf` and
`MailPreferencesStore`). Both HAD an owner — the Blazor component disposes them with itself — but a
component lives as long as its circuit, and every open circuit lives on past `IoPoolSiloTeardown` until
the host stops. So for every person with the page open at a stop, the owner's dispose came after the
cancel. The rule is therefore about the OWNER's lifetime, not the reader's: **any pooled subscription
whose owner can outlive the silo's stop — a singleton, the mesh hub, a circuit, a component — is also
handed to `hub.OwnUntilIoDrain`**, and the owner keeps the returned handle and disposes it as before.
The handle's early dispose ends the leg and FORGETS it, so a long-lived portal does not accumulate one
registration per page ever opened, and a repeat dispose after the drain's release is a no-op. Pinned in
MeshWeaver.Plugins by `SearchScopeReleasedBeforeThePoolCancelTest` (MeshWeaver.Mail.MicrosoftGraph.Test)
and `NotificationFeedReleasedBeforeThePoolCancelTest` (MeshWeaver.Blazor.Portal.Test), each with an
unowned control read the report must still name and a measured negative control.

**A layout area's render legs are the same ordering bug, owned by the area host.** With the readers
above owned, the stops still named a `LayoutAreaHost` family on BOTH pools at one stop: on `Layout`, the
area's init render (`Defer<EntityStoreAndUpdates>`, subscribed by `BuildInitialization`) and a nested
`RenderArea` leg; on `Query`, a `MeshQuery` fan-in opened at the same instant as that init render (both
321.0 s old) — the query the area's view generator subscribed under its render. The host disposes every
render subscription, but the host is disposed with its hub, and every hub outlives
`IoPoolSiloTeardown`. So `LayoutAreaHost` now subscribes its renders through
`IPooledSubscribeScheduler.SubscribeThroughPool(source, ownedUntilDrainBy)`, which hands each
subscription to `IoPoolRegistry.OwnUntilDrain` (the release line reads `LayoutAreaHost×N`); a render that
terminates, or that its area or host disposes first, forgets its registration. The one-argument overload
is unchanged for every other caller. Pinned by `LayoutRenderReleasedBeforeThePoolCancelTest`
(MeshWeaver.Graph.Test): a live area whose view is a standing mesh query, the registry disposed while the
area is subscribed, plus an unowned control query the report must name. **Negative control, measured:**
with the one-argument overload restored in `LayoutAreaHost`, the report names the init render's
`Defer<EntityStoreAndUpdates>` leg and the test fails.

**The data feed bound to an area is owned the same way (#8430).** `BindMarkdown`, `BindGrid`, the
`Template` binders and `SubscribeToDataStream` subscribe their feed beside the render, not under it, so
releasing the render leaves the feed attached. Two stops named `FeedbackMineFeed.Rows` for this reason. Every
feed the layout machinery subscribes now goes through `LayoutAreaHost.OwnFeed`, which hands it to the registry
(`IPooledSubscribeScheduler.OwnUntilDrain`). Pinned by the second case of
`LayoutRenderReleasedBeforeThePoolCancelTest`, which failed without the change. A live query that an area's own
code subscribes and passes to `host.RegisterForDisposal` is not covered: use a binder, or call
`hub.OwnUntilIoDrain`.

**A one-shot read is not a mesh-lifetime reader — and the line now says which way it is stuck.**
`EaGraphAuth.AddedAccountIds` (MeshWeaver.Plugins) kept appearing after the readers above were owned:
`Query(...).Where(Initial).Take(1).Select(...).Finally(scope.Dispose)`, still attached 180–6,675 s after
it opened, one per affected stop. That is not a reader to hand to `OwnUntilIoDrain` — owning it would
only hide a read that never ended. A `Take(1)` over a query either gets its Initial and disposes its
upstream, or gets the fan-in's stall terminal within `QueryInitialBudget`; staying attached means one of
two things, and the line could not say which:

- **The answer never reached the `Take`** — the read was lost between the merge and its consumer.
- **The answer was handed on and the call into the consumer never returned** — `Take` forwards the value
  BEFORE it completes and disposes its upstream, so a consumer that parks (or throws past every guard)
  leaves the read attached with its answer already delivered.

Two defects in the chain walk hid it. The walk took the first observer-typed field of each step as the
next one, and `Finally` declares `_sourceDisposable` — the sink ABOVE it, an observer too — before the
inherited `_observer`; finding that sink already visited, the walk ended, so every chain stopped at its
first `.Finally` and the consumer below was never named. Now an observer already on the chain is never
the next step, and each step prints the integer and boolean fields its own type declares:
`Count._ [_remaining=1]` reads "the answer never arrived", `_remaining=0` reads "delivered, and the
consumer never returned". The next stop that names this read names its consumer and which case it is.
Pinned by `IoPoolTest.Leak_line_walks_past_Finally_to_the_consumer_and_reads_the_take_counter`
(negative control, measured: without the already-visited check the line ends at the `Finally`).

**The walk follows a sink's own downstream, not a sibling — so it passes multi-input operators too.**
The next line (`EaGraphAuth.GetMailboxes`, a `Take(1)` read feeding a `SelectMany` that feeds a `Zip`)
ended at `Zip.SecondObserver`. The `Zip` sink declares its two inner observers (`_firstObserver`,
`_secondObserver`) before the inherited `_observer`, so from the first side the walk stepped SIDEWAYS
into the second side's observer, found nothing unseen there and stopped. The consumer below the `Zip` —
the thing that tells "parked inside the `SelectMany`'s inner subscribe" from "parked in the consumer
below the `Zip`" — was never named. The walk now ranks the candidate fields: a sink's own `_observer`
first (Rx's `Sink` and `AutoDetachObserver`), then an inner observer's `_parent` (the sink it feeds),
and any other observer-typed field only when neither exists.

Measured against Rx 7.0.0 by walking each operator's sinks with the pooled read on one input:

| Walk before this change | Operators |
|---|---|
| stopped at a sibling inner observer | two-source `Zip` (either side); the generated `Zip` and `CombineLatest` arities of three or more sources (`_observer1` … `_observerN`) |
| stepped into the wrong object | `Timeout(…, other)` when the fallback is a `Subject` — it is held in a field, and a `Subject` is an observer too |
| already reached the consumer | two-source `CombineLatest`, the list forms of `Zip`/`CombineLatest`, `Merge`, `Concat`, `Switch`, `SelectMany`, `WithLatestFrom`, `TakeUntil`, `SkipUntil`, `Sample`, `Join`, `Amb`, `Catch`, `Finally` |

Pinned by `IoPoolTest.Leak_line_walks_past_a_multi_input_operator_to_the_consumer`, one case per row of
the first two lines (negative control, measured: without the ranking every case fails). **Still not
covered:** a multicast (`Publish`/`Replay` + `RefCount`, any `Subject` a chain feeds) keeps its
observers in an array, so the line still ends at the `Subject` — which is at least named.

**A hosted service's schedule is an owner that outlives the silo's stop too.** Once the walk reached the
consumer, the stops on both production portals named one more core family, several legs per stop:
`GitHubWebhookProcessor.QueryConfigNodesAsSystem` reads reached from `ReconcileBranches` (through
`TriggerSyncAtCommit` and `MatchingSyncTargets`), 8 to 74 s old — a branch-reconcile pass in flight at
the stop. Their owner is `GitSyncBranchReconcileService`'s timer schedule, and that is disposed by the
service's `StopAsync`, which the host runs after `IoPoolSiloTeardown` has cancelled the pools. The
schedule is now handed to `hub.OwnUntilIoDrain`, so the drain disposes the pass before the cancel and
the later `StopAsync` finds it released. Pinned by `BranchReconcileReleasedBeforeThePoolCancelTest`
(MeshWeaver.Hosting.Test; negative control, measured: without the call the ownership count does not
move and the test fails).

**What this does NOT cover, stated so nobody reads it as covered.** `Invoke` and `InvokeStream` link
each leaf's token to the pool's. A leaf awaiting I/O whose cancellation completes inline (a
`Task.Delay(ct)`, some drivers) resumes its async body on the canceller, and the body's fault then
reaches the subscriber there. The pool cannot change where a library completes a cancelled task without
inventing its own dispatch thread, which is the thread-model trick ruled out here. No production
occurrence of that path has been seen. If one is, the fix belongs at that leaf.

**Pinned by** `IoPoolDrainRunsNoConsumerCodeTest` (the incident shape: a pooled query feeding a
`SelectMany` whose own gate another thread holds until teardown has returned; the drain returns inside
its budget with no residual, the consumer receives nothing, and the leak names the consumer's selector;
plus the owned shape, whose `.Finally` runs on the owner's thread). Also pinned by
`IoPoolTest.Drain_tears_down_an_unowned_SubscribeThroughPool_leg_names_it_and_delivers_nothing`,
`RoutingLegOwnershipTest` (Orleans' real `SiloLifecycleSubject`, with the hold, the owner's release and
`IoPoolSiloTeardown` in their real stop order) and
`OrderedRouteDispatcherDrainRecursionTest`. **The negative control was measured.** With the old callback
restored (`try { inner.Dispose(); } finally { observer.OnCompleted(); }`), the incident test fails. The
cancel parks in `SelectMany…Final()` for the whole drain budget, and `DrainAll` returns
`Query=1 [IoPool: the pool token's cancel had not returned …]`. The cycle breaks only when that budget
expires.

### 🚨 A leg its subscriber DISPOSED is owned — a throwing or still-running dispose never makes it a leak (#8510, #8430)

**The incident.** On a build that already carried every owner above, one silo stop still named a layout
area's init render (`Defer<EntityStoreAndUpdates>`, 3,314 s old) on `Layout` and 17 navigation probes
(`DefaultNodeNavigation.FolderProbes`, ~1,070 s old) on `Query` — 2026-11-29, 10:20:50Z, and in the same
second `ObjectDisposedException: … has released the shared connection this subscription would ride`. The
chains show the area's owned wrapper in place, i.e. the leg HAD an owner and was released.

**The defect.** `SubscribeThroughPoolCore` returned an Rx `CompositeDisposable(setup, inner, unregister,
region)`. Rx disposes its members in order with no guard, so one member that throws — the source chain
below `inner` raising `ObjectDisposedException` from its own teardown — abandoned the rest: the drain
registration was never unregistered, so the cancel later found an armed callback over an open source and
reported the leg as unowned, naming a consumer that had done everything right. The same report appeared
when the owner's dispose was still walking the source chain on another thread as the cancel landed.

**The contract now.** The leg's dispose runs EVERY step (setup, source, unregister, region release) whatever
an earlier one throws — the exception still reaches the owner — and publishes `disposing` first: a leg whose
subscriber has begun to dispose is owned, and the cancel does not report it. A leg nobody disposes is still
named. Pinned by `IoPoolDisposedLegIsNeverALeakTest` (negative control, measured: with the composite
restored, three of the four cases fail; the fourth, an undisposed leg, passes in both).

**Not established:** which source teardown threw in the 11-29 stop (the owner's exception is logged by the
disposing hub, not here). If a stop still names a leg after this, read the `ObjectDisposedException` stack
that follows it.

### 🚨 `IoPool.Unbounded` is LEDGERLESS — I/O on it does not exist to this drain

The three-phase drain only covers what it can *see*, and `IoPool.Unbounded` is invisible to it **by
construction**: its `CurrentInFlight` is unconditionally `0`, its `Invoke` is a bare
`Observable.FromAsync(io).SubscribeOn(TaskPoolScheduler.Default)`, and it lives outside the
registry — so `IoPoolRegistry.DrainAll()` never enumerates it, `TotalInFlight`/`WhenDrained` never
count it, and there is nothing to cancel, dispose, or join. The same blindness applies to every
other quiescence hold built on the ledgers (e.g. the silo's routing-quiescence hold). Phase 2
therefore reports a clean drain **while the unbounded I/O is still running** — and that straggler
is exactly the teardown SIGSEGV shape: a leftover Rx emission enters full hub construction after
the scope is disposed and faults on a span into the unloaded collectible ALC.

This is not hypothetical. `FileSystemStorageAdapter` took its registry as an *optional* parameter
with a `?? IoPool.Unbounded` fallback, and every production construction site silently dropped it —
the storage-adapter factory (the path every config-declared FileSystem data source takes) and both
`PersistenceExtensions` registration sites. Result: every file-system-backed mesh (the FutuRe
sample, the one file-system-data-source-backed space) ran **all** of its file I/O on the unbounded
pool, and issue #613's `exit=139` teardown crash recurred with zero failing tests in the trx —
the drain had nothing to join.

**The rule.** An adapter or service whose I/O must be drainable takes `IoPoolRegistry` as a
**REQUIRED constructor parameter** — the compiler then names every dropping site, which an optional
parameter never does ("check the call sites, not the declaration"). A DI factory or registration
lambda resolves the registry from the provider and **fails LOUDLY** — a thrown error naming the
missing registration and how to add it (`AddIoPools()`, which `MeshBuilder` calls by default) —
never a silent `?? IoPool.Unbounded`. A deliberate `IoPool.Unbounded` use must be written out
explicitly at the call site with a comment saying why bare-ThreadPool is correct there; a pure test
convenience is the only acceptable answer, and fixing the test to use a real registry is preferred.

**The only sanctioned `await` is that single three-phase drain at the boundary** — the **mesh teardown**,
the same in tests and in prod (the silo's mesh disposal at shutdown). Capture the mesh-scoped teardown
services *before* `Dispose()` (never resolve DI once disposal has begun), then drain all three, bounded:

```csharp
// ✅ The one drain, at the mesh-teardown boundary (test mesh OR prod silo shutdown).
//    Either call the canonical helper:
await mesh.TeardownAsync(TimeSpan.FromSeconds(15));   // MeshWeaver.Mesh.MeshTeardownExtensions

//    …or, if you drive Dispose() yourself, do the phases by hand:
var ioPools = mesh.ServiceProvider.GetService<IoPoolRegistry>();        // capture BEFORE Dispose()
var disposeQueue = mesh.ServiceProvider.GetService<AsyncDisposeQueue>();
mesh.Dispose();
// 🚨 ObserveCompletion, never Rx's ToTask bridge (forbidden repo-wide, 2026-08-30) and
//    never a bare `await disposalCompleted` either: both resume this method INLINE on the
//    hub's own disposal thread, which then has to run phases 2 and 3 while the mesh is
//    trying to finish tearing itself down. ObserveCompletion completes with
//    RunContinuationsAsynchronously, so the disposing thread is released immediately.
using var phase1Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
await mesh.DisposalCompleted
    .Catch<Unit, Exception>(_ => Observable.Return(Unit.Default))
    .FirstOrDefaultAsync()
    .ObserveCompletion(
        ex => logger.LogWarning(ex, "disposal faulted AFTER the wait settled"),
        phase1Deadline.Token);                                             // phase 1
var leakedIoLeaves = ioPools?.DrainAll() ?? 0;   // phase 2 — cancel + join, NOT a polled wait
if (disposeQueue is not null)
    await disposeQueue.DrainAsync(TimeSpan.FromSeconds(15));               // phase 3
// ONLY NOW dispose the service scope.
```

"Only drainage of async pipelines is allowed": the `await` lives at that one three-phase drain, the work
stays reactive. Same principle as `IIoPool` — the async boundary is pushed to the edge and bounded; it is
never an ambient `await` mid-flow. Full order + failure mode: [Mesh Lifecycle](/Doc/Architecture/MeshLifecycle). See also
[Asynchronous Calls](/Doc/Architecture/AsynchronousCalls).

🚨 **Ambient context does not cross the pool.** Work handed to `IIoPool` runs on a pooled thread whose
`ExecutionContext` is not yours: an `AsyncLocal` you set upstream is not readable inside the leaf, and a
value written inside the leaf is not visible to the caller. Capture what the leaf needs into the closure
before handing it over — see [AsyncLocal Across Scheduler Hops](/Doc/Architecture/AsyncLocalAcrossHops)
and, for identity specifically, [AccessContext Propagation](/Doc/Architecture/AccessContextPropagation).

### 🚨 The pool releases its gate on an ADMISSION COUNT, never on "is anyone running?"

`Dispose()` must not block (a synchronous 30 s join parks a pool thread while the leaves it waits for
need pool threads to observe cancellation — a starvation deadlock on a 4-vCPU runner). So it cancels,
returns, and lets the **last caller out** release `_gate` / `_poolCts` / the blocking-idle signal.
That makes "who is still using them?" the load-bearing question, and the obvious answers are all
wrong:

- `CurrentInFlight` is raised only once `WaitAsync` has **granted** a permit. A leaf between the
  grant and the increment holds a permit and counts as zero, so disposal releases the gate and the
  resumed leaf calls `Release()` on it (issue #2146).
- A `_disposed` flag read at the top of the entry point is read when the **cold observable is built**,
  while `_poolCts.Token` and `_gate.WaitAsync` are touched on **subscribe**. Everything the pool
  returns is cold, so that gap is arbitrarily wide — and a chain built during a render and subscribed
  as teardown lands threw `ObjectDisposedException` out of the reactive chain (#2134 / #2135).

`IoPool` therefore counts **admissions**, not executions: every path that may touch those primitives —
each of the four entry points, `Drain()`, and `Dispose()` itself — brackets its whole reach in
`TryEnterGateRegion()` / `LeaveGateRegion()`, and disposal completes only at zero. Entry is
publish-then-recheck (increment, then re-read the disposal flag; `Dispose` publishes the flag before
it reads the count), so of the two check-then-act orders at least one side always observes the other:
either disposal defers, or the caller is refused and answers `OperationCanceledException`. **A leaf
the pool will not run is a CANCELLATION, never an `ObjectDisposedException`** — that is the contract
the region exists to keep, and it is why there is no `catch (ObjectDisposedException)` anywhere in the
file. Adding one would hide a region that was never entered.

### 🚨 The admission count says OUTSTANDING, never PROGRESS — the grace needs a second counter

The drain's grace is a **stall bound, not a budget**: every completion restarts it, so a burst of ten
short writes drains in ten completions rather than one budget, and work that keeps finishing is never
cancelled. The obvious way to implement that — and the way it *was* implemented — is to take a
baseline of the admission count and wait for it to fall below it.

**That reads progress off a counter that moves in both directions.** `_gateUsers` is a live census:
it rises on an arrival exactly as far as it falls on a completion. And arrivals during a drain are
routine rather than exotic, because the pool creates them itself — `Invoke` and `InvokeStream` defer
their prologue to the ThreadPool (`SubscribeOn`), as does `SubscribeThroughPool`'s setup leaf, so a
leaf whose `Subscribe()` returned *before* the drain enters its gate region *after* the drain has
taken its baseline. (`InvokeBlocking` is the exception: its region is taken on the subscriber's
thread and spans the whole leaf.) Each such arrival then cancels out a
completion one for one, and the predicate cannot fire until **every** arrival has also finished:

| | what the pool did | what the grace saw |
|---|---|---|
| baseline | one leaf running | `outstanding = 1`, wait for `< 1` |
| +0 ms | three queued leaves reach the gate | `outstanding = 4` |
| +0 ms | the running leaf **finishes** | `outstanding = 3` — not `< 1` |
| +800 ms | the next leaf **finishes** | `outstanding = 2` — not `< 1` |
| +1600 ms | the next leaf **finishes** | `outstanding = 1` — not `< 1` |
| +2000 ms | *nothing has changed* | grace expires ⇒ **wedged**, cancel |

The per-completion grace had silently become one total budget for the whole queue. The pool made
progress four times in that window and the drain called it a stall, then cancelled a leaf 400 ms from
the end of work it was going to finish — accepted work discarded, which is precisely what the grace
exists to prevent and a contradiction of what the teardown contract promises: *teardown lets accepted
work finish and NAMES what it had to stop.* This did neither; it discarded the work and reported a
stall.

**So progress is now counted, not inferred.** `LeaveGateRegion` increments a monotone
`_admissionsCompleted` (published *after* the census decrement, so a drain that observes the
completion also observes the settled count behind it), and the two counters answer the two different
questions the loop actually asks:

```csharp
var seen = Volatile.Read(ref _admissionsCompleted);
while (Volatile.Read(ref _gateUsers) - 1 > 0)          // is anything still OUTSTANDING?
{
    var progressed = SpinWait.SpinUntil(
        () => Volatile.Read(ref _admissionsCompleted) != seen,   // has anything FINISHED?
        _drainGrace);
    if (!progressed)
        break;                                          // a whole grace, nothing finished ⇒ wedged
    seen = Volatile.Read(ref _admissionsCompleted);
}
```

A leaf that reaches the gate mid-drain now **extends** the drain — it is outstanding, so the loop
keeps going — and never consumes the grace of the leaf that finished before it. Nothing about the
cancel changed: a leaf that outlives a whole grace with nothing finishing is still wedged, still
cancelled, and still named in `CancelledLeafSites`.

#### How it was found, and why load was not the explanation

It surfaced as a 1-in-5 failure of `IoPoolTest.Drain_restartsTheGraceOnEveryCompletion_…` —
`Expected 3 … but found 1` — on a machine at load ~29 across 18 cores. **Saturation is the
condition, never the cause.** It changes nothing about the predicate; it only widens the window in
which a prologue lands on the far side of the baseline, which is what makes an arrival available to
mask a completion. Raising the grace, lengthening the leaves or widening the test's margin would
have bought slack against the load and left the defect exactly where it was.

`IoPoolDrainGraceTest` reproduces it on an **idle** machine instead, by arranging that ordering
structurally rather than waiting for load to arrange it: a test seam
(`IoPool.OnDrainGraceBaselineTaken`) runs on the drain's own thread the instant the baseline is
taken, subscribes the queued leaves there, and waits until each is provably *at the gate* before the
grace clock starts. The queue then outlasts one grace **by construction** — three 800 ms leaves
against a 2000 ms grace, and `Task.Delay` never fires early — so the red is structural and load can
only make it redder. Its sibling test is the control that keeps the fix honest: a leaf that reaches
the gate after the baseline and then *wedges* is still cancelled and still named, so the fix cannot
have degenerated into unconditional patience.

#### 🚨 The residue: a leaf between `Subscribe()` and its prologue is invisible, and that is separate

Closing this closes the masking, not the whole window. Between `Subscribe()` returning and the
ThreadPool running the prologue, a leaf is counted by nothing at all — the drain cannot extend a
grace for work it cannot see, and if the outstanding count reaches zero in that gap the grace simply
ends. **Three of the four entry points have such a window**, and the consequence is not the same in
each:

| entry point | region taken | consequence of the gap |
|---|---|---|
| `Invoke` / `InvokeStream` | inside the `SubscribeOn`'d body | the leaf is cancelled at its gate wait when it finally arrives, too late even to be **named** — accepted work discarded silently |
| `SubscribeThroughPool` (setup leaf) | outer region released in the subscribe's `finally`, before the leaf runs | milder: the drain registration is already **armed**, and the leaf re-checks its linked token before `source.Subscribe`, so the leg is refused and **terminated** rather than run after teardown. The use-after-unload precondition is not reopened; what is lost is that the drain does not *wait* for it |
| `InvokeBlocking` | subscriber's thread, spanning the whole leaf | **none** |

That window is the pool's own making and is structurally evident in the code, but it was **not** the
mechanism measured here and is not closed by this change. It is tracked as **#4555**, separately and
deliberately: closing it means moving the admission onto the subscriber's thread, which is a change
to the subscribe path — the same path #4530 / #4545 are editing — rather than to the drain. Both
defects can produce the same observable symptom, a queued leaf cancelled during a drain, which is
exactly why they are worth keeping apart.

### 🚨 The gate permit is the DRAIN'S SIGNAL — so a leaf publishes it LAST

`Drain()` joins by re-acquiring every permit and then reports `0`, which the contract spells as *"no
pool thread is still running"*. `CurrentInFlight` is the pool's own statement of the same fact. Those
two must never be able to contradict each other, and with the old ordering they could: the shared exit path
released the permit **before** it decremented `_inFlight`.

```csharp
// before — the permit is visible one Interlocked op too early
_gate.Release();
Interlocked.Decrement(ref _inFlight);
```

The defence written beside it was that the leaf is "two interlocked ops from done, no user code", so
nothing dangerous can still be running at the moment Drain observes the permit. That is true about ALC
safety and beside the point about accounting — and it quietly assumed the releasing leaf owns the
instant after `Release()`. It does not. Measured on #4448, the unwind of a cancelled leaf runs on a
`.NET TP Worker` while `Drain()` sits in `_gate.Wait()` on the mesh-teardown thread: the cancel
resumes the leaf's continuation on the ThreadPool, not inline on the `IoPool-cancel` thread, so the
two race on every drain that cancels a leaf. The leaf normally wins by a mile — one `lock xadd`
against Drain's remaining loop — which is why it surfaces about once per fleet-week, and why
`IoPoolTest.Drain_cancels_in_flight_leaves_and_joins_synchronously` failed on core #4417 (run
34970182190, shard 3, 2026-09-15) with **`Expected value to be 0 … but found 1`**, on a diff that
cannot reach `IoPool`. That is the ONE failure this explains: the sibling
`Dispose_doesNotBlockOnASlowPooledSubscriptionTeardown` in #4448 is a terminal that did not arrive,
takes a path that never calls `Drain()`, and stays open.

Decrementing first turns the permit into a real happens-before edge: the decrement is a full fence,
`Release()` publishes under the semaphore's lock, and Drain's `Wait()` acquires that same lock — so a
permit Drain holds **proves** the accounting behind it is already settled. No spin, no re-read, no
second signal.

```csharp
// after — the accounting is settled before the signal is published
Interlocked.Decrement(ref _inFlight);
_gate.Release();
```

**The ordering inverted because its original reason was removed elsewhere.** #2135 released first
because the exit path itself called `TryFinishDisposal()`, which disposed `_gate` the instant that
decrement took `_inFlight` to zero — the last leaf out disposed the semaphore and then released it
(seen in prod as a failed `Comments` render on the public instance). #2146 then moved that decision onto the
**admission** counter, and `TryFinishDisposal` now runs only from `LeaveGateRegion()` and returns
immediately unless `_gateUsers` is zero. All three callers of the exit path sit inside their own
region whose `finally` runs strictly after it, so `_gateUsers ≥ 1` throughout and the gate cannot be
disposed there in either order. The hazard was gone; the ordering it forced was not. This is the
general shape worth remembering: **an ordering justified by an invariant somewhere else becomes a
defect the moment that invariant is enforced by something better, and nothing points at it.**

#### Reproducing it

The window is two instructions wide and cannot be forced from outside the class — a sweep of 3,840
cancelled-leaf unwinds on an idle 18-core box reproduced it **zero** times, as did 26 class runs
under `DOTNET_PROCESSOR_COUNT=2` and full CPU saturation (#4448). The mechanism is instead proven by
*widening* the window in place: insert `Thread.Sleep(50)` between the two statements and

- with `Release()` first, `Drain_cancels_in_flight_leaves_and_joins_synchronously` fails **every
  run** with the exact merge-queue message, `but found 1`;
- with the decrement first, the same test passes with the same 50 ms delay still in place.

That is also why this page carries the analysis rather than a sweep-style guard test: a probabilistic
test that reproduces nothing on the hardware it runs on is a verification step that cannot fail.

#### The sibling failure is NOT this, and the difference is the thread

`IoPoolTest.Dispose_doesNotBlockOnASlowPooledSubscriptionTeardown` — a terminal that did not arrive
within 5 s, #4448's original subject — takes a path that never calls `Drain()` and is not explained
by the ordering above. Probing which thread delivers that terminal settles what it *cannot* be:

```
[run 0: terminal on 'IoPool-cancel', Dispose took 0 ms]   … 5 of 5 runs identical
```

`Dispose()` → `Thread.Start()` → `_poolCts.Cancel()` → the `SubscribeThroughPool` drain registration
→ `inner.Dispose(); observer.OnCompleted()` → the subscriber's handler is **entirely on the dedicated
`IoPool-cancel` OS thread**. No ThreadPool work item appears anywhere in it, and the subject the test
awaits is an `AsyncSubject` that has already latched, so the `await` replays without needing a
scheduled continuation either.

So **.NET ThreadPool starvation is ruled out for that assertion by construction**, not merely by
experiment — which also explains why a `DOTNET_PROCESSOR_COUNT=2` run could never have reproduced it,
while the very same regime *is* the right instrument for the `Drain` failure above, whose leaf
demonstrably unwinds on a `.NET TP Worker`. Two sibling tests in one class, and the thread is what
tells them apart. What is left standing for the open one is OS-level — and the section below settles
which half of it is ours to fix.

### 🚨 Teardown must not MINT the thread that delivers the terminal

`Drain()` and `Dispose()` used to call `new Thread(...).Start()` **per call**. That put OS thread
creation on the critical path of every pooled subscription's terminal: nothing downstream is
delivered until that thread exists *and* is first scheduled. Two independent reasons that is a
defect and not merely a cost:

- **It is a blocking call inside the method whose contract forbids blocking.** `Thread.Start()` takes
  the runtime's thread store lock and can queue behind a GC suspension. `Dispose()`'s own comment,
  three lines above the call, is *"DISPOSE MUST NOT BLOCK"* — the same shape as the inline
  `Cancel()` that #2394 removed from it, just one layer down.
- **The latency it adds is unbounded and invisible.** Every in-process instrument reads healthy while
  it elapses: `Dispose` returns in 0 ms, the awaited subject is a latched `AsyncSubject`, no gate
  permit moves, `CurrentInFlight`/`CurrentlyWaiting` are both 0.

So the canceller is now **started with the pool and parked** on a one-shot latch — a
`CancellationTokenSource`'s wait handle, because the wait is raised once, never resets, and lasts the
pool's whole lifetime, which is the one wait a *slim* spin-then-block primitive is documented not to
be for. `Drain()`/`Dispose()` raise that latch instead of minting a thread; `Drain()` joins on a
`ManualResetEventSlim` the canceller sets once `Cancel()` has *returned*, waited on with the drain
budget exactly like `_blockingIdle`, in place of `Thread.Join`. The requester
takes the gate region before raising the signal, exactly as it did before `Start()`, so `_poolCts` is
still provably alive when the canceller wakes; the canceller publishes the completion event **before**
handing that region back, because handing it back can complete disposal and dispose the very event a
`Drain()` would be waiting on. The thread exits as soon as the one cancel it exists for has run, and
`IoPoolRegistry` creates pools lazily by name, so the cost is one parked stack per resource class
actually in use, for as long as it is in use.

**Two consequences of owning a thread from the constructor, both of which had to be paid.** A thread
is a **GC root**, so a pool that nobody disposes no longer merely leaks a semaphore that the
collector reclaims — it parks a thread for the process's life. `ConcurrentDictionary.GetOrAdd` does
not promise its value factory runs once, so `IoPoolRegistry.Get` now records what it built and
disposes any candidate that lost the race, which wakes that canceller and lets it exit. And the
thread is started with `Thread.UnsafeStart()`, never `Start()`: `Start` captures the starting
thread's `ExecutionContext` and flows it for the thread's whole life, and a lazily-resolved pool is
started from *whatever* caller first touched that resource class — a hub turn serving a viewer,
say. A captured context would run every pooled subscription's downstream teardown under that user's
`AsyncLocal` identity, `AccessService.Context` included, and pin it until the pool died. Identity-
neutral is both correct and what the old shape gave for free, since it created the thread on the
mesh-teardown thread, which carries none.

#### What the widened window proves — and what it does not

The race is two thread-state transitions wide and 26 class runs across three load regimes reproduced
nothing, so the mechanism is established the same way #4466's was: by **widening the window in
place** and watching the verdict flip. Two wideners, because there are two distinct latencies and
only one of them is the pool's to remove:

| widener (6 s, in place) | before — thread minted at teardown | after — canceller parked from the constructor |
|---|---|---|
| **A** — thread *creation* costs 6 s (sleep before `Start()`) | **FAILS**: `Expected 00:00:06.0026424 to be less than 00:00:02 … Dispose must return immediately` | **PASSES** (6.1 s test, all of it paid in the constructor) |
| **B** — the canceller gets no timeslice for 6 s (sleep before `Cancel()`) | **FAILS**: *"…emit a value within 5s … The observable emitted nothing at all"* | **FAILS**, identically |
| none | passes | passes |

**A is the discriminator**: creation cost moved off the teardown path entirely. **B is the honest
half**: it reproduces the merge-queue failure *verbatim*, including the message, and the fix does not
change it — because "the OS did not run the thread" cannot be designed away while the cancel is
forbidden to run on the caller. What the change does is reduce that residue from *create a thread,
register it with the runtime, and have it first-scheduled* to *wake a thread that already exists*,
which needs no thread store lock, no stack allocation and no GC-safe-point transition.

So if this assertion ever fails again, the reading has already narrowed:
`IoPoolTest.Dispose_doesNotBlockOnASlowPooledSubscriptionTeardown` now asserts `CancellerIsAlive`
**before** the disposal it measures, and `TheCancellerThreadIsStartedWithThePool_NotAtTeardown` pins
the property on its own. A green line there with a red terminal below it means the thread existed and
the OS did not wake it — a host-level verdict, not a pool defect, and still never a reason to widen
the 5 s bound.

#### One forensic note on the occurrence, because it was read the other way round

The original triage read the failure as *"the pooled subscribe landing ~3.4 s late on a busy
ThreadPool, followed by `Within(5 s)` expiring"*, on the strength of *718 tests in 333 s* on that
shard. `test/xunit.runner.json` sets `maxParallelThreads: 1` and `parallelizeTestCollections: false`,
so **that assembly runs one test at a time** — the shard's 718 tests are never concurrent demand, and
only one `IoPoolTest` case ran in that job at all. The 8.39 s hole in the runner log
(17:54:16.97 → 17:54:25.36, with no other line in it) is this test plus the preceding class's mesh
teardown, not evidence of parallel load. The test's own precondition also passed, which rules the
ThreadPool leg out directly: `source.HasObservers` is only true once `source.Subscribe(observer)` has
run, so the subscribe had already landed before `Dispose()` was called.

### 🚨 A drain callback registered LATE runs on the SUBSCRIBER — so it is registered disarmed, before the leaf

The canceller thread (#2394, #4448) decides where `_poolCts.Cancel()` is **called**. It says nothing
about a callback that is **registered after** the cancel, and `CancellationToken.Register` on a token
that is already cancelled registers nothing at all: it runs the callback synchronously, on the
registering thread (#4524).

`SubscribeThroughPool` registers one such callback per subscription — `inner.Dispose();
observer.OnCompleted();`, the subscription's whole downstream teardown — and it registers it inside the
subscribe, on the subscriber's thread: a hub action block, a grain turn, `OrderedRouteDispatcher.DrainNext`.
The refusal that should keep it out is read when the cold observable is **built** (`_draining`), and the
admission region only refuses once `_disposing` is set, which `Drain()` never does. So a leg built a
moment before a drain and subscribed as its cancel lands is admitted, reaches `Register` on a cancelled
token, and runs its teardown on the subscriber. Two orderings reach it, and the second is worse:

| order on the subscriber | what the late callback is |
|---|---|
| cancel lands before the setup leaf gets a pool thread | a *second* terminal — the setup leaf's cancelled gate wait also reports one, from the pool; whichever arrives first is the one downstream sees |
| the setup leaf (started first) opens the source, **then** the cancel lands, **then** `Register` runs | the leg's **only** terminal |

**The fix changes the order, not `Drain()`'s admission.** The registration is created **first** and
**disarmed**; `armed` is published (with `Interlocked.Exchange`) once `Register` has returned; only then
is the setup leaf started. That publication is the synchronisation point. A callback that finds itself
unarmed ran before it — inline inside `Register`, or on the canceller at any moment up to the
`Exchange`, including after `Register` returned — so the cancel was requested before the setup leaf
exists, and that leaf cannot miss it: its linked token is created cancelled, its gate wait throws, and
its error arm delivers `OnCompleted` from a pool thread. The CTS's state transition and the arm are
both full fences, so a callback reading `armed == 0` and a leaf reading the token as uncancelled cannot
both happen. Starting the leaf after the registration also removes the second row: the source is never
opened without an armed registration covering it. The two producers share one exactly-once latch, so
the hand-off is explicit; the producer that takes it delivers the terminal in a `finally`, so a
throwing source `Dispose()` cannot leave the latch taken and the observer unterminated.

Neither shape the issue sketched closes the window. Refusing new regions in `Drain()` still admits a
subscribe that was already past its region check when the grace expired and the cancel ran. Checking
`IsCancellationRequested` before registering is check-then-act against the same cancel — and "route the
terminal through the canceller" has nothing to route to, because that thread exits once its one cancel
has run.

**Proven by widening, not sweeping.** `IoPoolLateDrainRegistrationTest` builds the leg while the pool is
alive, lets `Drain()` complete — it joins the cancel — and only then subscribes from a dedicated thread,
so the entire drain sits inside the window. The one other producer of a terminal, the setup leaf, is
parked at a test seam (`IoPool.OnSubscribeSetupLeafStarting`) until `Subscribe()` has returned; without
it the test would pass whenever the pool thread happened to win the race. Against main's ordering
(seam only) it fails every run with `Did not expect value to be 10` — the subscriber's own thread id; with
the fix it passes, and reverting the fix lines and **rebuilding** turns it red again.

**What this did not cover** was the other way a terminal reaches the caller's thread: a leg the pool
*refuses*. That was filed as #4530 and is the section below.

### 🚨 A REFUSED leg terminates off the subscriber's thread as well

A refusal is what every entry point answers once the pool is terminal — `Cancelled<T>()` for a leg
**built** after `Drain()`/`Dispose()`, and the admission region's own `observer.OnError(...)` for one
built while the pool was alive and **subscribed** after disposal began. Both ran on Rx's *immediate*
scheduler, so the terminal was delivered inside the caller's `Subscribe()` call, on the caller's
thread. Measured on `main`, 50 subscribes per cell from a dedicated thread:

| entry point | refusal | terminal | on the subscriber's thread | median |
|---|---|---|---|---|
| `Invoke` · `InvokeStream` · `InvokeBlocking` · `SubscribeThroughPool` | built after `Drain()` / after `Dispose()` | `OnError(OperationCanceled)` | **50/50, inside `Subscribe()`** | 0.3–1.2 µs |
| `InvokeBlocking` · `SubscribeThroughPool` | built before `Dispose()`, subscribed after | `OnError(OperationCanceled)` | **50/50, inside `Subscribe()`** | 0.5–1.0 µs |
| `Invoke` · `InvokeStream` | built before `Drain()`/`Dispose()`, subscribed after | `OnError(TaskCanceled)` | 0/50 — already off-thread | 13–30 µs |
| `SubscribeThroughPool` | built before `Drain()`, subscribed after | `OnCompleted` | 0/50 — the #4524 fix | 27 µs |

So **an admitted leaf's terminal already came from a pool thread and only the refusal was handed back
to the caller** — the one thread this pool exists to keep work off.

**The consequence is not symmetry, it is stack depth.** `OrderedRouteDispatcher.DrainNext` subscribes
the next leg for a destination from the previous leg's terminal, and says why that is safe: *"No
recursion depth to worry about: every leg is subscribed through the pool, which hops to a thread-pool
thread, so a leg can never complete inside its own subscribe call."* Once refusals are inline that
premise is false, and the drain walks the destination's whole backlog by recursion. Measured
(`OrderedRouteDispatcherDrainRecursionTest`, 32 legs queued behind an in-flight head): completions ran
at stack depths **31 → 248**, about 7 frames per leg, 65 `DrainNext`/`Enqueue` frames under the last
one — all on the pool's single `IoPool-cancel` thread, inside `_poolCts.Cancel()`. A destination's
backlog is deepest exactly when a saturated silo goes down, which is when this path runs.

**The fix is the scheduler, not a gate.** `Cancelled<T>()` throws on `TaskPoolScheduler.Default`, and
the admission region's refusal is scheduled there too (`RefuseOffSubscriber`, whose returned disposable
is the scheduled item, so an unsubscribe cancels it). That is the same scheduler every admitted leaf
already terminates on. After the change the first two rows above read **0/50** on the subscriber's
thread at 7–12 µs, and the recursion test's spread collapses.

**What it costs, measured rather than asserted.** A refusal takes 4.4 µs at the median instead of
0.5 µs (p95 9.8 µs) — inside the 13–30 µs an admitted leaf's cancellation already costs. With every
ThreadPool worker deliberately saturated, 41 of 50 refusals arrived within 500 ms and the slowest took
291 ms: a refusal now queues for the pool the way the work it refuses would have.

🚨 **And a delayed refusal is not free at teardown, which is worth stating precisely.** The POOL joins
nothing on it — no permit, no admission region, so `Drain()`/`Dispose()` neither wait for it nor report
it. A CONSUMER does: `RoutingGrain.Dispatch` releases its `RoutingQuiescence` slot from the leg's
`.Finally`, and `RoutingQuiescenceSiloParticipant` holds the silo stop until that count reaches zero.
So under a saturated ThreadPool a refusal can delay that hold, bounded by the hold's own 30 s budget,
after which it names the residual and the silo proceeds. That is the trade: a *bounded* delay under
saturation, against an *unbounded* stack and downstream teardown on a hub turn. A dedicated thread
would dodge the ThreadPool and buy back the worse half — every refusal's downstream teardown
serialised behind the slowest one, which is the shape #2394 is about — so the shared pool is the
deliberate choice, not the convenient one.

🚨 **One cell in that matrix was a different defect, fixed separately as #4545 — the section below.**

### 🚨 A blocking leaf the POOL cancels FAULTS; one the SUBSCRIBER cancels stays silent

`InvokeBlocking` starts its work with a token linked to the pool's, so a drain, a dispose and an
unsubscribe all land the task on `IsCanceled`. The continuation's arm named one of them — *"Unsubscribed
before completion — silent teardown"* — and stayed silent for all three. The other two are the pool
ending the caller's work:

- a leaf still **queued** on the limited-concurrency scheduler when `Drain()` cancels the pool, and
- a leaf **built before a drain and subscribed after**, whose task is created with an already-cancelled
  token, so its delegate never runs at all.

Measured on the second: **0 terminals in 50 subscribes** — the one cell of the matrix where a
subscriber got neither `OnNext`, `OnError` nor `OnCompleted`. That is the #1789 shape: the `.Finally`
that releases a route slot and advances a FIFO never runs, and a caller with a bounded wait sees only
its own timeout.

**The terminal is a FAULT, and the choice is forced by what callers do with a completion.**
`InvokeBlocking<T>` emits one value and completes, so an empty completion does not read as "cancelled"
— it reads as *"the IO ran and produced nothing"*, and this codebase folds exactly that into a value:

| caller | what an empty completion becomes |
|---|---|
| `CatalogLayoutAreas` (install completeness) | `DefaultIfEmpty()` → the **Undeclared verdict** — its own comment: *"an absent record is a value here … never a silence"* |
| `InstalledPackageRepairService.TargetPartitionIsGone` | `DefaultIfEmpty(true)` → **"the partition is present"** |
| `PublishedBundleCatalogue` | the rule in one line: *"'I could not look' is NOT 'there is nothing here', and the difference decides the verdict"* |

A cancelled read that completed empty would be read as a successful negative answer by all three. The
siblings agree: `Invoke`/`InvokeStream` already fault with `TaskCanceledException` when the pool cancels
them, and every refusal answers `OperationCanceledException` — so a cancellation-shaped fault is also
the only terminal that keeps the three value-producing entry points identical.
`SubscribeThroughPool` is the one surface that COMPLETES on a drain, and it is not a counter-example:
a change feed's terminal carries no value, nobody reads a result out of it, and its job is to run the
`.Finally` bookkeeping (#1789).

**The discrimination is explicit, because the task cannot tell you.** The subscription's disposable
publishes `unsubscribed` before it cancels, and the arm reads it: the subscriber's own cancellation
stays silent (after a dispose nothing may be delivered), the pool's gets
`OperationCanceledException`.

🚨 **And WHERE that terminal is delivered decides whether the drain covers it.** The continuation runs
before its own `finally` hands the leaf's region back, and `TryFinishDisposal` refuses to complete
disposal while any region is open — so delivering **inline there** puts the subscriber's teardown
strictly inside the window `Disposed` closes, which is the window a caller waits on before releasing
the mesh and unloading collectible ALCs. Scheduling it away would put it *after* that join. Measured,
same scenario both ways (a leaf queued behind a parked head, then `Dispose()`):

```
always scheduled:  head released → Disposed fired → queued OnError      (terminal ~200 µs AFTER the join)
delivered inline:  head released → queued OnError → Disposed fired      (terminal INSIDE the join)
```

So the arm delivers inline, and schedules only in the one case that cannot be delivered there: a token
already cancelled when the continuation was ATTACHED runs it on whoever subscribed, and a terminal must
never run on that thread (#4530). Nothing of that leaf ever ran — no delegate, no slot — so it is a
refusal in all but name and takes the refusal's path, with the refusal's stated trade.
`IoPoolCancelledBlockingLeafTest.ACancelledBlockingLeafsTerminal_RunsBeforeDisposedReportsTheJoin`
pins the ordering, and fails on the always-scheduled shape by the microseconds above.

**The whole matrix, measured after the change** (50 subscribes per cell, from a dedicated thread):
16 of 16 cells deliver a terminal, **0 of 16 on the subscriber's thread**, medians 7–17 µs. The
previously-silent cell answers `OperationCanceledException` at 9.7 µs. The only `OnCompleted` left is
`SubscribeThroughPool` on a drain, which is the deliberate exception above. Pinned by
`IoPoolRefusedLegTerminatesOffSubscriberTest` (the matrix, now including that cell) and
`IoPoolCancelledBlockingLeafTest` (the queued-then-drained path, and the unsubscribe that must stay
silent).

### 🚨 ADMISSION is taken on the subscriber's thread, so "accepted" means one thing

Three of the four entry points deferred their whole prologue to the ThreadPool (`SubscribeOn`) and
took their admission region **inside** it. Between a caller's `Subscribe()` returning and that
prologue running, the leaf was counted by **nothing** — not `_gateUsers`, not `_inFlight`, not
`CurrentlyWaiting`. The caller believed the work was queued; the pool did not know it existed
(#4555).

`Drain()` waits while anything is outstanding and gives it a grace. A leaf in that window is
outstanding to nobody, so the drain never enters the grace at all, cancels the pool token, and the
leaf then arrives to find itself cancelled — too late even to be counted in
`LeavesCancelledAfterGrace`, which is captured *before* the cancel. **Measured on `main`**, subscribing
one leaf and draining immediately: **50 of 50** for `Invoke` and **50 of 50** for `InvokeStream` lost
the work, terminated the subscriber with a cancellation, and reported `LeavesCancelledAfterGrace == 0`.
That is accepted work discarded in silence — the exact outcome #3291 forbids (*teardown lets accepted
work finish and NAMES what it had to stop*).

**The fix is where the region is taken, not a new counter.** `Invoke`, `InvokeStream` and
`SubscribeThroughPool`'s setup leaf now enter the region **synchronously, on the subscriber's thread**
— which is what `InvokeBlocking` always did — and the leaf claims it when its prologue starts:

```csharp
if (!TryEnterGateRegion())
    return RefuseOffSubscriber(observer);          // a refusal still leaves on a POOL thread (#4530)

var regionOwner = 0;                               // 0 unclaimed · 1 the leaf · 2 an unsubscribe
// prologue:   if (Interlocked.CompareExchange(ref regionOwner, 1, 0) != 0) throw …   // already released
// unsubscribe: if (Interlocked.CompareExchange(ref regionOwner, 2, 0) == 0) LeaveGateRegion();
```

The CAS is the whole protocol, and it exists because **only one of the two may release**: a leaf that
has started still touches `_gate` and `_poolCts`, so an unsubscribe releasing the region under it
would reopen the hole #2146 closed. A leaf that never started is released by the unsubscribe, so a
subscription dropped before its prologue cannot leak a region and park `Disposed` forever.

What does **not** change: the work still runs on a pool thread (the `SubscribeOn` is untouched — only
the admission moved), refusals still leave off the subscriber's thread, and the region still ends with
the **setup leaf** for `SubscribeThroughPool`, never with the long-lived subscription — holding it for
a live change feed would park disposal behind every feed routed through the pool.

**What it costs.** `Disposed` now waits for a leaf that has been accepted but whose prologue has not
run, where before it could complete and leave that leaf to be refused on arrival. That is the correct
direction — the pool waits for work it accepted — and it is bounded by the ThreadPool getting to the
prologue. Pinned by `IoPoolAcceptedWorkIsAccountedTest`, which parks a prologue on
`IoPool.OnLeafPrologueStarting` (so the leaf is inside the window by construction, not by racing it)
and then asserts both halves of the contract: the drain **spends its grace**, and the leaf it has to
cancel is **counted**. On `main` it fails at `Expected 0 to be greater than 0`.

---

## Applied to (current scope)

| Pool | Used by |
|---|---|
| **Http** | `McpRemoteMeshClient` (MCP mirror), Social publishers (`ScheduledPostPublisher` / `PostStatsRefresher` / `PastPostIngestJob`), `CopilotConnectStrategy` (SDK calls), `KernelExecutor` (`#r nuget` restore), `GoogleGeocodingService` (geocode fan-out) |
| **Process** | `MeshPlugin.RunTests` (`dotnet test` via `Process.Start`), `ClaudeConnectStrategy` / `CopilotConnectStrategy` (CLI spawn + scrape) |
| **Compile** | `KernelExecutor.RunOnePass` (the interactive Roslyn script compile+execute). REPL order is serialised by the submission pump — `submissions.Select(RunSubmission).Concat().Subscribe()`, which subscribes the next submission only after the previous completes — *not* by a lock. The pool only bounds compiles across kernels and shares the gate with NodeType compilation, so a script compile and a NodeType compile never race on the same collectible-ALC assembly file (the deadlock a thread dump caught) |
| **FileSystem** | `TypeSource` initial-data load, `MeshExtensions` post-creation handler invoke |
| **`pg:{adapter}` / Cosmos** | `PostgreSqlStorageAdapter` (**writes only** — `Write`, `WriteMany`, `Delete`, `DeleteIfExists`, `SavePartitionObjects`, `DeletePartitionObjects`), `PostgreSqlPartitionStorageProvider` (provisioning), `PostgreSqlVersionQuery`, `PostgreSqlPartitionedMeshQuery`, `CosmosStorageAdapter`, `CosmosMeshQuery`. Every DB round-trip is pooled — but a **read** goes to `pg-read:`, never here (see the write/read split above) |
| **`pg-read:{adapter}`** | `PostgreSqlStorageAdapter` reads — the query paths via `ReadPooled`, plus `Read`, `ReadMany`, `Exists`, `FindBestPrefixMatch`, `ResolvePath`, `ListChildPaths`, `ListDescendantPaths`, `GetPartitionObjects`, `GetPartitionMaxTimestamp`, `ListPartitionSubPaths` |

**The sweep is complete.** `Observable.FromAsync` no longer appears anywhere in `src/`, `test/`, `samples/`, or `memex/` — the only occurrence is sealed inside `IoPool`. The former "migration debt" query/storage sites (`PostgreSqlMeshQuery` family, Cosmos, file-system adapters) are now pooled; orchestration that isn't an I/O leaf (layout view generators, message-delivery and routing bridges) was rewritten as pure reactive composition (`Observable.Create` / `Defer` + `Task.ToObservable()`), never `FromAsync`.

---

## Cross-references

- [Asynchronous Calls](/Doc/Architecture/AsynchronousCalls) — rule 9, "the async boundary lives at the real I/O edge".
- [Aggregating Providers](/Doc/Architecture/AggregatingProviders) — "the async boundary lives at the I/O edge", pool-at-the-edge.
- [Orleans Task Scheduler](/Doc/Architecture/OrleansTaskScheduler) — per-hub schedulers and the `SubscribeOn` offload this complements.
