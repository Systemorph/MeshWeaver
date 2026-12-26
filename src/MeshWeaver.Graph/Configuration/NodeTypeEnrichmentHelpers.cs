using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using MeshWeaver.Data;
using MeshWeaver.Layout;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Graph.Configuration;

/// <summary>
/// Static replacement for <c>NodeTypeService.EnrichWithNodeType</c> and its
/// supporting methods. Stateless: no in-memory dictionaries, no cross-silo
/// change-feed subscription. The MeshNode IS the cache.
///
/// <para>The slow path consumes the single shared NodeType stream from
/// <see cref="IMeshNodeStreamCache"/> — one <c>Replay(1).RefCount()</c>
/// subscription per NodeType path, kept in the cache's concurrent
/// dictionary. The cache's <c>MaybeKickCompile</c> side-effect fires the
/// compile exactly once on first touch. There is no dedicated "node-type
/// service hub": <c>GetMeshNodeStream</c> for a remote path already returns
/// an <c>ISynchronizationStream</c> that runs on its own hub, so the mesh
/// hub's workspace can request it without re-entry risk.</para>
/// </summary>
internal static class NodeTypeEnrichmentHelpers
{
    /// <summary>
    /// Slow-path budget — the wall clock that runs ONLY while the NodeType is making no
    /// progress (see <see cref="WaitForCompileSettled"/>: the deadline is disarmed with
    /// <c>Observable.Never</c> for as long as a compile is genuinely in flight). On expiry we
    /// fall back to <see cref="WithCompilationErrorOverlay"/> so the per-instance hub still
    /// activates — with an error-overlay HubConfiguration so the operator sees the diagnostic
    /// instead of a dead grain.
    ///
    /// <para>🚨 <b>THIS BOUND MUST FIRE STRICTLY BEFORE
    /// <see cref="MessageHubConfiguration.DefaultRequestTimeout"/> (60 s), OR IT DELIVERS
    /// NOTHING.</b> It is an INNER bound nested inside the caller's request ceiling, and the
    /// rule <c>ReadBudget</c> states for every such pair applies here verbatim: <i>a bound
    /// nested inside another bound must be able to fire FIRST, because it is the only one that
    /// knows WHICH read starved.</i> This constant was 60 s — exactly equal to the ceiling — so
    /// the overlay it exists to produce could never reach the caller inside the caller's own
    /// window. Every such activation surfaced as the ceiling's generic <c>"No response received
    /// in hub …"</c>, and the specific, correct message the overlay already carries —
    /// <c>"NodeType 'X' is not registered (referenced by instance '…')"</c> — had never once
    /// been seen in production. The same collision is recorded from the test side in
    /// <c>OrleansDynamicCompilationTest</c>, where an equal Fact timeout preempted the
    /// framework's graceful sink and left "five sessions theorising from that silence".</para>
    ///
    /// <para><b>Why lowering it costs nothing.</b> The budget never bounded a legitimate
    /// compile: it is disarmed while one is in flight, and in-flight VISIBILITY is
    /// <see cref="InFlightOverlayGrace"/> (5 s to a live progress overlay that self-heals onto
    /// the real hub via <see cref="WithOverlaySelfHeal"/>). So this number governs exactly one
    /// case — nothing is compiling and the type stream still has not settled, i.e. a dangling
    /// or unreachable NodeType — where the entire remaining wait is dead time. 30 s keeps the
    /// margin the surrounding design has always argued for (enough for the chained
    /// SubscribeRequest to land its Initial frame) while leaving a full 30 s for the overlay to
    /// be built and delivered inside the caller's ceiling.</para>
    ///
    /// <para>Internal rather than private so the ordering invariant can be pinned by a test
    /// rather than restated in a comment — see <c>NodeTypeOverlayBudgetTest</c>.</para>
    /// </summary>
    internal static readonly TimeSpan SlowPathTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long an activation may sit behind an IN-FLIGHT compile before it stops waiting
    /// silently and settles onto the compilation-in-progress overlay
    /// (<see cref="WithCompilationInProgressOverlay"/>) instead. Not a compile bound: the
    /// compile keeps running and the overlay self-heals onto the real hub when it lands
    /// (<see cref="WithOverlaySelfHeal"/>). A short compile finishes inside the grace and
    /// activates the real hub directly — no overlay churn, no visible flicker; anything
    /// longer (a framework-bump sweep queues EVERY dynamic type) gets a live progress page
    /// instead of a parked activation that only ends at the caller's 60 s request timeout
    /// as a blank "Area unavailable".
    /// </summary>
    internal static readonly TimeSpan InFlightOverlayGrace = TimeSpan.FromSeconds(5);

    public static IObservable<MeshNode> EnrichWithNodeType(
        IMessageHub meshHub,
        MeshConfiguration meshConfiguration,
        IMeshNodeCompilationService? compilationService,
        MeshNode node,
        ILogger? logger = null)
    {
        // Re-enrichment short-circuit. Activation calls this method twice on the
        // same node — once via MeshCatalog.GetNodeForRouting → ConfigResolver,
        // and once via MessageHubGrain.OnActivateAsync's
        // ResolveHubConfigurationObservable. Once HubConfiguration is set
        // (either by a successful slow-path resolve or by
        // WithCompilationErrorOverlay), running the slow path again can't
        // change the answer inside the same 30 s window — the NodeType stream
        // hasn't been touched. Without this short-circuit the second call
        // stacks another SlowPathTimeout on top of the first (the
        // WithCompilationErrorOverlay output has HubConfiguration set but
        // AssemblyLocation null, so a fast-path that required both never
        // matched). Result: 60 s+ activation, missed
        // MessageHubGrain.DeliverMessage WaitAsync(30 s), every per-instance
        // hub of an un-settled NodeType unreachable. Repro:
        // NodeTypeEnrichmentDoubleCallTest.
        if (node.HubConfiguration != null)
            return Observable.Return(node);

        // Built-in / static-linked NodeType node (a NodeType-catalog partition root, e.g. @Harness):
        // its NodeTypeDefinition content NAMES the registered static C# type whose HubConfiguration
        // it links to. Resolve that delegate from the static registry BY NAME — NOT via this node's
        // own NodeType ("NodeType"), which would wrongly activate the NodeType editor. This is the
        // read half of the catalog dissociation: Postgres owns the single node at the bare path,
        // while the in-memory (definition-only) static node supplies the non-serialisable delegate.
        // See Doc/Architecture/NodeTypeCatalogs.md.
        if (node.Content is NodeTypeDefinition { StaticTypeName: { Length: > 0 } linkedType })
        {
            var linked = meshHub.ServiceProvider.FindStaticNode(linkedType);
            if (linked is { HubConfiguration: { } linkedCfg })
                return Observable.Return(ApplyEntry(node, linkedCfg, linkedType, meshConfiguration));
        }

        var nodeType = node.NodeType;
        // No NodeType at all: there is no node-specific configuration to resolve, so hand the node
        // back UNCHANGED and let MeshNodeHubFactory apply the mesh default chain — exactly once.
        // Applying it here as well is what made the chain run twice (#1684).
        if (string.IsNullOrEmpty(nodeType))
            return Observable.Return(node);

        // Static-provider fast-path: IStaticNodeProvider-registered NodeTypes
        // ship HubConfiguration in-process (the delegate doesn't survive
        // serialisation, so we MUST find them locally before opening a remote
        // stream). Look up the provider that owns the requested NodeType path
        // and apply its config directly.
        var providerNode = meshHub.ServiceProvider
            .GetServices<IStaticNodeProvider>()
            .SelectMany(p => p.GetStaticNodes())
            .FirstOrDefault(n => string.Equals(n.Path, nodeType, StringComparison.OrdinalIgnoreCase));
        if (providerNode is { HubConfiguration: { } hubCfg })
        {
            return Observable.Return(ApplyEntry(
                node, hubCfg, nodeType, meshConfiguration));
        }

        // 🚨 THE CLOSED TYPE SET (ClosedTypeSet, P1 of the control instance). Everything below this
        // line resolves a type from the DATABASE — the existence probe, the NodeType row's stream,
        // its compile or its adopted bundle. A closed mesh activates only what its image registered
        // in code (the fast path above), so a type that missed it is refused HERE, named, before
        // any of that runs: no probe, no subscription, no self-heal watching for a row to appear —
        // a row appearing can never change the answer. The refusal is terminal for this activation
        // and says what would change it (an image that registers the type).
        if (meshHub.ServiceProvider.IsClosedTypeSet())
        {
            var refusal = ClosedTypeSet.RefusalFor(nodeType, node.Path);
            logger?.LogWarning(
                "EnrichWithNodeType: {Refusal}", refusal);
            return Observable.Return(WithClosedTypeSetOverlay(node, nodeType, refusal));
        }

        // Fast existence probe: before opening the slow-path subscription
        // (which waits SlowPathTimeout = 30s for the NodeType's stream to
        // emit), do a one-shot query for path:{nodeType}. If nothing comes
        // back, no NodeType is registered anywhere — fail FAST with a clear
        // diagnostic instead of stranding the activation for 30s on a stream
        // that will never emit.
        var queryCore = meshHub.ServiceProvider.GetService<IMeshQueryCore>();
        if (queryCore != null)
        {
            // 🚨 ONE probe per NodeType, shared by every waiter (memex 2026-11-23: a burst of
            // Benchmarks/BenchmarkRun activations cost 700 probes, each a 3 s timeout, which starved
            // the silo thread pool). The cache is keyed by the query core so it dies with the mesh.
            return NodeTypeProbeCache.For(queryCore).GetOrProbe(
                nodeType,
                () => ProbeOnce(meshHub, queryCore, nodeType, logger))
                .SelectMany(result =>
                {
                    var (outcome, collision) = result;
                    if (outcome == ProbeOutcome.Missing)
                    {
                        // Something else holds the path: the same refusal the slow path reaches.
                        if (collision is not null)
                            return Observable.Return(
                                NonDeclarationOverlay(node, nodeType, collision, meshHub, logger));
                        var msg =
                            $"NodeType '{nodeType}' is not registered (referenced by instance '{node.Path}'). " +
                            $"Either register the type via AddXxxType() in your mesh builder, or fix " +
                            $"the instance's NodeType field. Activation cannot proceed.";
                        logger?.LogWarning(
                            "EnrichWithNodeType: NodeType '{NodeType}' has no static registration and no persisted node at that path — applying error overlay to '{InstancePath}'",
                            nodeType, node.Path);
                        // Self-heal with a NULL version gate — there is no type
                        // node at all yet; the first usable state (the type gets
                        // registered/imported and compiled later) recycles this
                        // instance off the overlay.
                        return Observable.Return(
                            WithOverlaySelfHeal(
                                WithCompilationErrorOverlay(node, nodeType, msg),
                                meshHub, nodeType, typeVersionAtOverlay: null, logger));
                    }
                    if (outcome == ProbeOutcome.Indeterminate)
                    {
                        // 🚨 INDETERMINATE IS NOT A VERDICT — so it must not be as FINAL as
                        // "definitely absent". This branch used to return a terminal overlay,
                        // and THAT is the one-way degradation behind the memex 2026-08-09
                        // '@Store' incident: every self-update roll changes the framework hash,
                        // all ~240 dynamic NodeTypes rebuild sequentially (~10 min), the 3 s
                        // probe loses that race for a handful of them, and the instance is
                        // bound — for the grain's whole lifetime — to a config that never ran
                        // the type's `WithContentType<T>()`. Its row's '$type' then resolves on
                        // NO registry, MeshNodeTypeSource degrades Content to an untyped
                        // JsonElement, and the value renders empty / reactive waits time out
                        // long after the type finished compiling. It is a RACE, so it hit only
                        // 2 of 5 pods in 24 h — the worst kind of "works on the other pod".
                        //
                        // The remedy is NOT a bigger NodeTypeProbeTimeout (that just moves the
                        // race). The probe exists for exactly ONE job: fail FAST when the mesh
                        // ANSWERS "nothing is registered there" (the Missing branch above). An
                        // unanswered lookup grants no licence to fail fast, so we fall through
                        // to the same reactive path a Registered outcome takes:
                        // BuildEnrichmentChain subscribes the NodeType's OWN mesh-node stream
                        // and settles the moment the type actually shows up — registration and
                        // compile completion ARE emissions on that stream. No poll, no timer,
                        // no retry loop: the re-resolution is the framework's own observable.
                        // The wait is bounded exactly as the Registered path is
                        // (WaitForCompileSettled: a wall clock only while NOTHING is
                        // compiling, disarmed while a compile is genuinely in flight), and it
                        // still ends in the graceful sink — an overlay whose copy names the
                        // unanswered LOOKUP, never "correct the code".
                        return BuildEnrichmentChain(
                            meshHub, meshConfiguration, compilationService, node, nodeType, logger,
                            afterIndeterminateProbe: true);
                    }
                    return BuildEnrichmentChain(meshHub, meshConfiguration, compilationService, node, nodeType, logger);
                });
        }

        return BuildEnrichmentChain(meshHub, meshConfiguration, compilationService, node, nodeType, logger);
    }

    /// <summary>
    /// Existence probe timeout — short on purpose, and short is SAFE because a
    /// timeout here is not a verdict. The probe is a one-shot "does a node at
    /// path:{nodeType} exist" query against the static and storage providers;
    /// missing-type scenarios should surface in &lt;1s on a healthy mesh, and
    /// that ANSWERED absence is the only thing this budget is allowed to decide
    /// (<see cref="ProbeOutcome.Missing"/> → fail fast with the "not registered"
    /// overlay).
    ///
    /// <para>🚨 A probe that does not answer inside the budget yields
    /// <see cref="ProbeOutcome.Indeterminate"/>, which falls through to the
    /// normal reactive enrichment chain — so widening this number can never be
    /// the fix for a type that "renders empty after a deploy". The old code DID
    /// treat a timeout as terminal, and under a post-roll recompile storm
    /// (~240 dynamic NodeTypes rebuilding sequentially) that permanently bound
    /// healthy instances to a fallback config.</para>
    /// </summary>
    private static readonly TimeSpan NodeTypeProbeTimeout = TimeSpan.FromSeconds(3);

    /// <summary>The single uncoalesced probe. Callers go through <see cref="NodeTypeProbeCache"/>.</summary>
    private static IObservable<(ProbeOutcome Outcome, MeshNode? Collision)> ProbeOnce(
        IMessageHub meshHub, IMeshQueryCore queryCore, string nodeType, ILogger? logger)
    {
        var probeRequest = MeshQueryRequest.FromQuery($"path:{nodeType}") with
        {
            UserId = WellKnownUsers.System,
        };
        // RunAsSystem, never Observable.Using(ImpersonateAsSystem) — see #1790.
        return meshHub.ServiceProvider.GetService<AccessService>()
            .RunAsSystem(() => queryCore.Query<MeshNode>(probeRequest, meshHub.JsonSerializerOptions))
            .Where(c => c.ChangeType is QueryChangeType.Initial or QueryChangeType.Reset)
            .Take(1)
            .Timeout(NodeTypeProbeTimeout)
            // The probe asks "is a NodeType REGISTERED at that path", not "does ANY node live there"
            // (Systemorph/MeshWeaver#2230/#2231) — see ProbeCollision.
            .Select(probe =>
            {
                var collision = ProbeCollision(probe.Items, meshHub.JsonSerializerOptions);
                return (
                    Outcome: probe.Items.Count == 0 || collision is not null
                        ? ProbeOutcome.Missing
                        : ProbeOutcome.Registered,
                    Collision: collision);
            })
            // A FAULTED probe is NOT an EMPTY one (#641): keep INDETERMINATE apart from Missing.
            // Logged ONCE per shared probe, not once per waiter.
            .Catch<(ProbeOutcome Outcome, MeshNode? Collision), Exception>(ex =>
            {
                logger?.LogWarning(ex,
                    "EnrichWithNodeType probe for NodeType '{NodeType}' faulted ({ExceptionType}) — registration is INDETERMINATE, not missing",
                    nodeType, ex.GetType().Name);
                return Observable.Return((ProbeOutcome.Indeterminate, (MeshNode?)null));
            });
    }

    /// <summary>
    /// Coalesces the existence probe: one in-flight probe per NodeType, shared by all waiters.
    /// A <see cref="ProbeOutcome.Registered"/> answer is kept for the life of the query core (a
    /// registered type does not become unregistered under a running mesh); Missing and
    /// Indeterminate are kept only for <see cref="NegativeTtlMs"/> so a burst of activations
    /// shares ONE answer (a faulted probe must not fan out into N timeouts) while a type that
    /// gets registered a moment later is still found. Scoped to the query core instance, so
    /// there is no process-wide mutable state.
    /// </summary>
    internal sealed class NodeTypeProbeCache
    {
        internal const long NegativeTtlMs = 5000;
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, NodeTypeProbeCache> Scopes = new();

        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Entry> entries
            = new(StringComparer.OrdinalIgnoreCase);

        internal static NodeTypeProbeCache For(object core) => Scopes.GetValue(core, _ => new());

        private readonly Func<long> clock;

        internal NodeTypeProbeCache() : this(() => Environment.TickCount64) { }

        /// <summary>Seam for tests: an injectable millisecond clock.</summary>
        internal NodeTypeProbeCache(Func<long> clock) => this.clock = clock;

        private sealed class Entry
        {
            public readonly System.Reactive.Subjects.AsyncSubject<(ProbeOutcome Outcome, MeshNode? Collision)> Result = new();
            public readonly object Gate = new();
            public IObservable<(ProbeOutcome Outcome, MeshNode? Collision)>? Source;
            public IDisposable? Connection;
            public int Waiters;
            public volatile bool Done;
            public volatile bool Keep = true;
            public long CompletedAt;
        }

        internal IObservable<(ProbeOutcome Outcome, MeshNode? Collision)> GetOrProbe(
            string nodeType, Func<IObservable<(ProbeOutcome Outcome, MeshNode? Collision)>> probe)
        {
            while (true)
            {
                var fresh = new Entry();
                var entry = entries.GetOrAdd(nodeType, fresh);
                if (!ReferenceEquals(entry, fresh))
                {
                    var expired = entry.Done && !entry.Keep
                        && clock() - entry.CompletedAt > NegativeTtlMs;
                    if (!expired)
                        return Attach(entry);
                    if (!entries.TryUpdate(nodeType, fresh, entry))
                        continue;
                }
                // We own the new entry: build the one probe; it runs while someone waits on it.
                var owner = fresh;
                try
                {
                    owner.Source = probe();
                }
                catch (Exception ex)
                {
                    // Construction threw: never leave a half-built entry that waiters would hang on.
                    entries.TryRemove(new KeyValuePair<string, Entry>(nodeType, owner));
                    owner.Keep = false;
                    owner.Done = true;
                    owner.Result.OnError(ex);
                    throw;
                }
                return Attach(owner);
            }
        }

        /// <summary>
        /// A waiter on the shared probe. 🚨 The probe's subscription is a REFCOUNTED connection: the
        /// first waiter starts it, and when the LAST unfinished waiter leaves it is disposed. A probe
        /// subscribed once and never tied to anyone outlived the mesh that asked (an in-flight
        /// <c>path:{type}</c> query kept its lease on a module generation's IMeshQueryProvider past
        /// teardown, so the generation could not unload — Plugins#1785). A later waiter starts a new
        /// connection; the answer is published to the same entry.
        /// </summary>
        private IObservable<(ProbeOutcome Outcome, MeshNode? Collision)> Attach(Entry entry)
            => Observable.Create<(ProbeOutcome Outcome, MeshNode? Collision)>(observer =>
            {
                var subscription = entry.Result.Subscribe(observer);
                SingleAssignmentDisposable? link = null;
                IObservable<(ProbeOutcome Outcome, MeshNode? Collision)>? source = null;
                lock (entry.Gate)
                {
                    entry.Waiters++;
                    if (!entry.Done && entry.Connection is null && entry.Source is { } built)
                    {
                        source = built;
                        entry.Connection = link = new SingleAssignmentDisposable();
                    }
                }
                if (link is not null && source is not null)
                    link.Disposable = source.Subscribe(
                        r =>
                        {
                            lock (entry.Gate)
                            {
                                entry.Keep = r.Outcome == ProbeOutcome.Registered;
                                entry.CompletedAt = clock();
                                entry.Done = true;
                                entry.Connection = null;
                            }
                            entry.Result.OnNext(r);
                            entry.Result.OnCompleted();
                        },
                        ex =>
                        {
                            lock (entry.Gate)
                            {
                                entry.Keep = false;
                                entry.CompletedAt = clock();
                                entry.Done = true;
                                entry.Connection = null;
                            }
                            entry.Result.OnError(ex);
                        },
                        () =>
                        {
                            lock (entry.Gate)
                            {
                                if (entry.Done) return;
                                entry.Keep = false;
                                entry.CompletedAt = clock();
                                entry.Done = true;
                                entry.Connection = null;
                            }
                            entry.Result.OnCompleted();
                        });
                return Disposable.Create(() =>
                {
                    subscription.Dispose();
                    // Disposed INSIDE the gate, before Connection becomes null-visible, so a new waiter
                    // can never start a second subscription while the old one is still being torn down.
                    lock (entry.Gate)
                    {
                        if (--entry.Waiters == 0 && !entry.Done)
                        {
                            entry.Connection?.Dispose();
                            entry.Connection = null;
                        }
                    }
                });
            });
    }

    /// <summary>
    /// What the type-existence probe actually established. The three answers are
    /// deliberately distinct: "the type is not registered" (the author's problem)
    /// and "the lookup did not answer" (the platform's problem) call for opposite
    /// remedies, and collapsing them is what made a lookup timeout read as a
    /// compile failure.
    /// </summary>
    internal enum ProbeOutcome
    {
        /// <summary>A node exists at the NodeType path — proceed with enrichment.</summary>
        Registered,

        /// <summary>The probe answered, and nothing is registered at that path.</summary>
        Missing,

        /// <summary>The probe timed out or faulted — registration is UNKNOWN, not absent.</summary>
        Indeterminate
    }

    /// <summary>
    /// Describes the node squatting on a NodeType's path when it is PROVABLY not a NodeType
    /// declaration — otherwise <c>null</c>. This is the difference between "a node exists there"
    /// and "a NodeType is registered there", which only diverge when two things claim one name:
    /// a Store plugin root at <c>Feedback</c> versus the NodeType at <c>Feedback/Feedback</c>
    /// (Systemorph/MeshWeaver#2230/#2231).
    ///
    /// <para>🚨 <b>The test is deliberately one-sided</b>: it may only ever say "definitely not a
    /// declaration", never "definitely is one". A false positive fails an activation that would
    /// have worked, so every uncertain shape has to fall through to the existing chain —
    /// which is why BOTH of these must hold, for EVERY returned candidate:</para>
    /// <list type="bullet">
    ///   <item>the node DECLARES a NodeType that is not <see cref="MeshNode.NodeTypePath"/> — a
    ///     null/empty <c>NodeType</c> proves nothing (several built-in declarations, e.g. Role and
    ///     Group, leave it unset), and one that says <c>NodeType</c> is a declaration by
    ///     construction;</item>
    ///   <item>and its content does not convert to a <see cref="NodeTypeDefinition"/>. Untyped
    ///     JSON deserialises into one happily, so this branch is only reached by content typed as
    ///     something else entirely — <c>PluginContent</c> in the incident.</item>
    /// </list>
    ///
    /// <para>No logger is passed to <c>ContentAs</c> on purpose: a non-convertible candidate is
    /// this method's normal input, and the caller logs the collision once with both sides. The
    /// unexplained <c>As&lt;NodeTypeDefinition&gt; for Feedback: value is PluginContent</c> line
    /// that WAS the only evidence is exactly what this replaces.</para>
    ///
    /// <para>🚨 The per-candidate predicate itself is
    /// <see cref="NodeTypeDeclarationProbe.IsProvablyNotADeclaration"/>, shared with the WRITE
    /// boundaries through <see cref="INodeTypeDeclarationProbe"/>. It used to be a second copy
    /// here, and while the copies agreed the two boundaries did not — the write side asked
    /// existence only, accepted the collision, and left activation to refuse an instance that was
    /// already persisted (#5008/#2231). One predicate is what stops them drifting again.</para>
    /// </summary>
    /// <summary>
    /// <see cref="NodeTypeDeclarationProbe.IsProvablyNotADeclaration"/> over a possibly-null
    /// emission — a stream that has not produced a node proves nothing, which is the one-sided
    /// contract.
    /// </summary>
    private static bool IsProvenNonDeclaration(
        MeshNode? typeNode, System.Text.Json.JsonSerializerOptions options) =>
        typeNode is not null
        && NodeTypeDeclarationProbe.IsProvablyNotADeclaration(typeNode, options);

    /// <summary>
    /// The refusal for an instance whose NodeType path is occupied by something that is not a
    /// declaration — reached from the existence probe's <see cref="ProbeCollision"/> and from the
    /// SLOW PATH, the routes that bypass the probe: an <see cref="ProbeOutcome.Indeterminate"/> probe
    /// (a 3 s lookup that did not answer on a busy replica) and a host that registers no
    /// <see cref="IMeshQueryCore"/> at all.
    ///
    /// <para>🚨 <b>One fact, one sentence, whichever route found it.</b> Both routes come through
    /// here, because an operator who has met one has learned the other; the
    /// difference between the two routes is the platform's business, not theirs. Before this, the
    /// slow path produced no sentence at all: <see cref="IsCompileSettled"/> admits a node that is
    /// not a declaration "in ANY readable shape" as SETTLED, so the instance bound the bare
    /// default chain immediately — no type, no areas, nothing naming the cause — and the only
    /// trace was the bare <c>As&lt;NodeTypeDefinition&gt; for Feedback: value is PluginContent</c>
    /// line a predicate on the way emitted at Error (#5008/#2231). Measured: that route settled in
    /// ~3 s (the probe's own budget) with a null <c>HubConfiguration</c>, NOT at
    /// <see cref="SlowPathTimeout"/>.</para>
    ///
    /// <para>The self-heal gate is NULL, exactly as the probe's is: what is wrong here is that
    /// something else holds the path, so the first usable state at it — whenever the collision is
    /// resolved, by either side moving — is what should recycle this instance.</para>
    /// </summary>
    private static MeshNode NonDeclarationOverlay(
        MeshNode node, string nodeType, MeshNode occupantNode, IMessageHub meshHub, ILogger? logger)
    {
        // Error, not Warning, and it names both sides: a name COLLISION is a misconfiguration someone
        // has to resolve, so the line is actionable without a second incident.
        logger?.LogError(
            "EnrichWithNodeType: path '{NodeType}' is occupied by a node that is not a NodeType declaration ({Collision}) — instance '{InstancePath}' has no type to bind to; applying error overlay",
            nodeType, NodeTypeDeclarationProbe.Describe(occupantNode), node.Path);
        return WithOverlaySelfHeal(
            WithPathOccupiedOverlay(node, nodeType, occupantNode),
            meshHub, nodeType, typeVersionAtOverlay: null, logger);
    }

    private static MeshNode? ProbeCollision(
        IReadOnlyCollection<MeshNode> candidates,
        System.Text.Json.JsonSerializerOptions options)
    {
        if (candidates.Count == 0)
            return null;
        foreach (var candidate in candidates)
        {
            if (!NodeTypeDeclarationProbe.IsProvablyNotADeclaration(candidate, options))
                return null;
        }
        return candidates.First();
    }

    /// <param name="afterIndeterminateProbe">
    /// True when the existence probe reached NO verdict and this chain is the
    /// re-resolution that replaces it (see the <see cref="ProbeOutcome.Indeterminate"/>
    /// branch of <see cref="EnrichWithNodeType"/>). It changes nothing about how the
    /// chain WAITS — only what the overlay says if the wait also comes up empty: the
    /// cause is then the unanswered LOOKUP, not an unsettled build, so the operator is
    /// not sent chasing a compile that was never consulted (#641's mistake, one layer
    /// down).
    /// </param>
    private static IObservable<MeshNode> BuildEnrichmentChain(
        IMessageHub meshHub,
        MeshConfiguration meshConfiguration,
        IMeshNodeCompilationService? compilationService,
        MeshNode node,
        string nodeType,
        ILogger? logger,
        bool afterIndeterminateProbe = false)
    {
        // Slow path: subscribe to the NodeType MeshNode stream directly via
        // the mesh hub's workspace. The workspace's per-(addr, ref) cache
        // dedupes the underlying SubscribeRequest so concurrent activations
        // share ONE upstream subscription; each subscriber's Take(1) gets
        // the current ISynchronizationStream.Current value (or the next
        // emission past it).
        //
        // 🚨 This read does NOT bypass IMeshNodeStreamCache — a comment here claimed it did,
        // for long enough that people reasoned about freshness from the claim.
        // GetMeshNodeStream(path) resolves the cache and reads through its per-path
        // ReplaySubject(1), so a mirror whose upstream has gone SILENT replays its last value to
        // every future subscriber and nothing evicts it (fault-eviction needs a fault; idle
        // eviction needs zero subscribers). That is #2409, and it is why the overlay decision at
        // the end of this method confirms against storage before committing an instance to the
        // compile-progress page — see ConfirmInFlightAgainstStorage.
        //
        // 🚨 Freshness contract — the activation reads from the mesh hub's
        // workspace cache, which is updated asynchronously by DataChangedEvent
        // fan-out from the per-NodeType hub. A test that writes to the
        // per-NodeType hub and then activates a new instance MUST wait for
        // the mesh hub's workspace to see the post-write state before
        // creating the instance — otherwise the activation reads a pre-write
        // snapshot. See CodeEditRecompileTest for the canonical wait shape
        // (Mesh.GetWorkspace().GetMeshNodeStream(path).Where(...).Take(1)).
        // Wrap the slow path in Observable.Defer so the eager call to
        // meshHub.GetWorkspace() (which throws synchronously if IWorkspace
        // isn't registered — e.g. the mocked IMessageHub in
        // NodeTypeEnrichmentDoubleCallTest) surfaces as an OnError that the
        // outer .Catch handler turns into a compilation-error overlay,
        // instead of bubbling up before the caller can compose .Catch.
        return Observable.Defer(() => BuildSlowPath(
            meshHub, meshConfiguration, compilationService, node, nodeType, logger))
            .Catch<MeshNode, Exception>(ex =>
            {
                // Surface at Warning. The previous Debug level hid the prod
                // root cause behind the operator-visible "compilation error"
                // overlay: every per-instance hub of an unsettled NodeType
                // logged nothing while clients saw "no Overview". Warning
                // makes the cause visible in Grafana/Loki at production
                // log levels.
                logger?.LogWarning(ex,
                    "EnrichWithNodeType slow path for '{NodeType}' faulted ({ExceptionType}) — applying compilation-error overlay for '{InstancePath}'",
                    nodeType, ex.GetType().Name, node.Path);
                // Build a user-actionable message — TimeoutException's bare
                // "The operation has timed out." gives the operator nothing
                // to act on. Tell them which NodeType, which budget, and
                // where to look. The timeout is NOT a compile error — the
                // build simply hasn't settled (mesh restart in progress,
                // recompile storm-queued, per-NodeType hub unreachable) — so
                // that page swaps the "correct the code" copy for the
                // auto-recovery story (see UnsettledBuildIntro/Guidance).
                var timedOut = ex is TimeoutException;
                // 🚨 When we got here BECAUSE the registration lookup never answered, the
                // honest cause is still "the lookup did not answer" — the build was never
                // consulted, so "the build did not settle" would be a guess dressed as a
                // diagnostic. Keep the LookupTimedOut copy and name BOTH budgets that
                // elapsed, so the operator can tell a slow storage/mesh-hub from a genuinely
                // unsettled compile.
                var lookupNeverAnswered = timedOut && afterIndeterminateProbe;
                // 🚨 A PARKED type is a compile error, not an unsettled build. It reaches this
                // handler in ~0 ms (WaitForCompileSettled's parked short-circuit) instead of after
                // a 60 s budget, and it must render the "correct the code" copy — the recorded
                // Roslyn error IS the remedy. Routing it through BuildNotSettled would tell the
                // operator "no code change needed; it will self-heal" about a type that has
                // deliberately stopped recompiling until its source changes.
                var parked = ex as NodeTypeParkedException;
                var userMessage = parked is not null
                    ? $"NodeType '{nodeType}' failed to compile and is parked — instance "
                      + $"'{node.Path}' cannot bind to it until the type's source is fixed.\n"
                      + $"{parked.ParkedError ?? "(no error text recorded)"}"
                    : lookupNeverAnswered
                    ? $"The registration lookup for NodeType '{nodeType}' did not complete within "
                      + $"{NodeTypeProbeTimeout.TotalSeconds:0}s, and the type did not show up on its own "
                      + $"stream within a further {SlowPathTimeout.TotalSeconds:0}s.\n"
                      + $"Instance '{node.Path}' is rendering this fallback until the lookup succeeds."
                    : timedOut
                    ? $"NodeType '{nodeType}' build did not settle within {SlowPathTimeout.TotalSeconds:0}s.\n"
                      + $"Instance '{node.Path}' is rendering this fallback until the type's build settles."
                    // A non-timeout abort still isn't the author's code: name the
                    // exception TYPE, exactly as RunCompile does for a non-Roslyn abort.
                    : $"NodeType '{nodeType}' could not be prepared for instance '{node.Path}'\n"
                      + $"{ex.GetType().Name}: {ex.Message}";
                var (intro, callToAction, guidance) = OverlayCopy(
                    parked is not null ? OverlayCause.CompileFailed
                    : lookupNeverAnswered ? OverlayCause.LookupTimedOut
                    : timedOut ? OverlayCause.BuildNotSettled
                    : OverlayCause.EnrichmentFaulted);
                // Self-heal with a NULL version gate: no type node is in hand
                // here, and a currently-usable state would have settled instead
                // of timing out — so the first usable emission is genuine news
                // and recycles this instance off the overlay.
                return Observable.Return(
                    WithOverlaySelfHeal(
                        WithCompilationErrorOverlay(node, nodeType, userMessage,
                            guidance: guidance, intro: intro, callToAction: callToAction),
                        meshHub, nodeType, typeVersionAtOverlay: null, logger));
            });
    }

    /// <summary>
    /// Slow path body — extracted so the entire body (including the eager
    /// <see cref="WorkspaceExtensions.GetWorkspace"/> resolution) sits inside
    /// the surrounding <c>Observable.Defer</c>, turning synchronous setup
    /// failures into observable OnError emissions.
    /// </summary>
    private static IObservable<MeshNode> BuildSlowPath(
        IMessageHub meshHub,
        MeshConfiguration meshConfiguration,
        IMeshNodeCompilationService? compilationService,
        MeshNode node,
        string nodeType,
        ILogger? logger)
    {
        var typeStream = meshHub.GetWorkspace().GetMeshNodeStream(nodeType);
        // The self-heal Pending flip below is INFRASTRUCTURE (it un-strands a stale-Ok
        // NodeType so the compile watcher rebuilds the assembly cache). It fires on a
        // workspace-stream emission, off the originating user's thread — so it must run as
        // System, exactly like RunCompile / NodeTypeCompilationActivity. Under the ambient
        // user it was denied on read-only partitions (Doc), leaving the NodeType stranded.
        var enrichAccessService = meshHub.ServiceProvider.GetService<AccessService>();

        // Self-heal: stale `Status=Ok + null LatestAssembly{Collection,Path}`
        // is on-disk JSON written before the AssemblyLocation→AssemblyStore
        // refactor — Status looks settled but there's nothing to resolve via
        // IAssemblyStore, so activation strands with an error overlay. Flip
        // CompilationStatus = Pending once on first observation; the
        // compile-watcher on the per-NodeType hub picks it up, recompiles,
        // and emits a fresh Status=Ok WITH the new fields populated.
        // The Where below is now strict on those fields, so the slow-path
        // Take(1) keeps waiting until the healed emission arrives.
        var healSub = typeStream
            // ContentAs, never `is NodeTypeDefinition` — the #1669 blindness on un-materialized
            // JSON emissions; see ArmStaleAssemblySelfHeal's predicate note.
            //
            // 🚨 No logger, for the reason ProbeCollision states: this is a PREDICATE, and a type
            // node whose content is not a declaration is its normal input — the path may be
            // occupied by something else entirely (a Store/Plugin root at the bare `Feedback`).
            // Passing the logger reported that normal input at Error as a bare, subject-free
            // `As<NodeTypeDefinition> for Feedback: value is PluginContent` line naming neither
            // the instance nor the reason. That line was the whole of #2231's evidence for a
            // month, and it is why the incident could never go quiet: the collision IS reported,
            // once and by name, by the terminal branch below.
            .Where(t => t?.ContentAs<NodeTypeDefinition>(meshHub.JsonSerializerOptions) is { } stale
                && stale.CompilationStatus == CompilationStatus.Ok
                && (string.IsNullOrEmpty(stale.LatestAssemblyCollection)
                    || string.IsNullOrEmpty(stale.LatestAssemblyPath))
                // Static-provider NodeTypes legitimately have null fields
                // here — their HubConfiguration is delegate-only, never
                // backed by a stored assembly. The static fast-path above
                // already handled them; only get here for dynamic types.
                && t.HubConfiguration is null)
            .Take(1)
            // 🚨 RunAsSystem, never `Observable.Using(AccessContextScope.AsSystem, …)` (#1444/#1790)
            // — and `AccessContextScope.AsSystem(x)` IS `x.ImpersonateAsSystem()`, so the helper
            // does not make the shape a different animal. Rx forwards OnNext BEFORE Using disposes
            // its resource, so the subscriber below runs with `system-security` still ambient, and
            // the scope is then disposed on whichever thread the inner observable terminates —
            // latching a long-lived stream-emission thread. RunAsSystem seals both ends inside the
            // one Subscribe and delivers notifications under the subscriber's own identity; the
            // cold Update inside keeps its emission-time behaviour exactly.
            .SelectMany(_ => enrichAccessService.RunAsSystem(
                // No logger, same reason as the predicate above — this lambda re-applies it.
                () => typeStream.Update(curr =>
                    curr.ContentAs<NodeTypeDefinition>(meshHub.JsonSerializerOptions) is { } d
                    && d.CompilationStatus == CompilationStatus.Ok
                    && (string.IsNullOrEmpty(d.LatestAssemblyCollection)
                        || string.IsNullOrEmpty(d.LatestAssemblyPath))
                        // THE Pending door (#3390): the self-heal dispatches against the live
                        // inputs, so it records them — an unstamped flip made every release
                        // request arriving during the heal park and re-fire, compiling twice.
                        ? curr with
                        {
                            Content = NodeTypeCompilationHelpers.DispatchPending(d, meshHub)
                        }
                        : curr)))
            .Subscribe(
                _ => logger?.LogInformation(
                    "EnrichWithNodeType: self-healed stale Status=Ok with null assembly for {NodeType} — flipped to Pending to trigger recompile",
                    nodeType),
                ex => logger?.LogWarning(ex,
                    "EnrichWithNodeType: self-heal Pending flip for {NodeType} faulted",
                    nodeType));

        // 🚨 An in-flight type that still names a build this process can load is BINDABLE, not a
        // wait: the instance renders on the last-good build now and the stale-assembly watcher
        // picks up the rebuild when it lands (IsBindableWhileCompiling). The guards are the same
        // live environment ApplyStreamResult judges HasUsableBuild with, so the wait and the bind
        // cannot disagree about what "loadable here" means.
        var guards = NodeTypeCompilationHelpers.GuardsOf(meshHub);
        var settled = typeStream
            .Do(typeNode => logger?.LogInformation(
                "[COMPILE-TRACE] Slow-path typeStream emission for {NodeType} (instance={InstancePath}): HubConfig={HasHub} Status={Status} Coll={Coll} Path={Path}",
                nodeType, node.Path,
                typeNode?.HubConfiguration is not null,
                typeNode.ContentAs<NodeTypeDefinition>(meshHub.JsonSerializerOptions)?.CompilationStatus,
                typeNode.ContentAs<NodeTypeDefinition>(meshHub.JsonSerializerOptions)?.LatestAssemblyCollection ?? "(null)",
                typeNode.ContentAs<NodeTypeDefinition>(meshHub.JsonSerializerOptions)?.LatestAssemblyPath ?? "(null)"))
            // 🚨 A PROVEN NON-DECLARATION IS A NAMED REFUSAL, not a silent default bind — and this
            // clause is ORDERED BEFORE IsBindableOrSettled deliberately, because that predicate
            // already admits the shape. IsCompileSettled's first arm reads, verbatim: "Not a
            // NodeTypeDefinition in ANY readable shape — a plain node at a path used as a type.
            // Nothing to wait for; ApplyStreamResult applies the default config deliberately." So
            // an instance whose NodeType names a path a Store/Plugin root occupies bound the bare
            // default chain — no type, no areas, no diagnostic — which IS the condition
            // Doc/Architecture/DanglingNodeTypes exists to describe, arrived at on purpose
            // (#5008/#2231).
            //
            // 🚨 It is a REVERSAL of that branch for one case, and the ground is that the OTHER
            // route through this same method already decided the opposite: when the existence
            // probe answers, ProbeCollision (#2245) refuses by name and applies an error overlay.
            // Two routes through one method giving opposite verdicts for one condition is the
            // drift, and the probe's is the verdict that names the cause. The narrowing is the
            // one-sided test, so anything uncertain still takes the old branch.
            .Where(typeNode => IsProvenNonDeclaration(typeNode, meshHub.JsonSerializerOptions)
                || IsBindableOrSettled(typeNode, meshHub.JsonSerializerOptions, guards))
            .Take(1);

        // 🚨 Fresh-pod wedge fix: DON'T cut short an in-flight compile with a fixed
        // wall-clock. RunCompile ALWAYS writes a terminal Ok/Error, so once a compile
        // is genuinely in flight the wait is bounded by the compile FINISHING — which
        // on a cold pod compiling dozens of dynamic types (each queued on the Compile
        // IoPool) legitimately runs past SlowPathTimeout. WaitForCompileSettled arms
        // the wall-clock ONLY while nothing is compiling (the genuine "type is stuck /
        // misconfigured, no compile coming" case → overlay, the graceful sink) and
        // DISARMS it the moment a Pending/Compiling state is observed. Never a
        // timeout-that-caches mid-compile (the wedge that a manual recycle had to heal).
        return WaitForCompileSettled(
                typeStream, settled, SlowPathTimeout,
                () => new TimeoutException(
                    $"NodeType '{nodeType}' has no compile in flight and did not settle " +
                    $"within {SlowPathTimeout.TotalSeconds:0}s."),
                scheduler: null, options: meshHub.JsonSerializerOptions,
                inFlightGrace: InFlightOverlayGrace,
                parkedFault: ParkedFaultProbe(meshHub, nodeType))
            .Finally(healSub.Dispose)
            // An in-flight emission with nothing loadable behind it is the grace path (the
            // settle predicate rejects it): activate the progress overlay now and let its
            // self-heal recycle the instance when the compile lands. An in-flight emission that
            // still names a loadable last-good build is BOUND, exactly like a settled one — see
            // IsBindableWhileCompiling.
            .SelectMany(typeNode => IsProvenNonDeclaration(typeNode, meshHub.JsonSerializerOptions)
                ? Observable.Return(NonDeclarationOverlay(node, nodeType, typeNode!, meshHub, logger))
                : RoutesToInFlightOverlay(typeNode, meshHub.JsonSerializerOptions, guards)
                ? ConfirmInFlightAgainstStorage(meshHub, nodeType, typeNode, node.Path, logger)
                    .SelectMany(confirmed => RoutesToInFlightOverlay(confirmed, meshHub.JsonSerializerOptions, guards)
                        ? WithCompilationInProgressOverlay(node, nodeType, confirmed, meshHub, logger)
                        : ApplyStreamResult(
                            confirmed, node, nodeType, meshConfiguration, compilationService, meshHub, logger))
                : ApplyStreamResult(
                    typeNode, node, nodeType, meshConfiguration, compilationService, meshHub, logger));
    }

    /// <summary>
    /// Re-reads the NodeType from STORAGE before an instance is committed to the
    /// compilation-in-progress overlay, and returns whichever node is authoritative.
    ///
    /// <para>🚨 This closes the asymmetry that made #2409 permanent. The overlay's self-heal watcher
    /// already re-evaluates against storage (<see cref="AuthoritativeTypeRead"/>) — but only the BIND
    /// path decides what an activating instance actually serves, and the bind path read the mesh
    /// hub's mirror. `IMeshNodeStreamCache` hands every consumer one process-wide
    /// <c>ReplaySubject(1)</c> per path; when the owner's sync stream goes SILENT (not faulted) that
    /// subject replays its last value forever, and nothing evicts it: fault-eviction needs a fault,
    /// and idle-eviction needs zero subscribers — which the overlay's own watchers guarantee can
    /// never happen. A <c>Compiling</c> snapshot latched that way makes this branch DETERMINISTIC,
    /// not occasional: every activation reaches the overlay after the grace, the self-heal correctly
    /// reads storage, sees a usable build and recycles, and the re-enrichment binds the same latched
    /// snapshot again. Heal → recycle → re-poison, which <c>OverlayHealBudget</c> then spaces out to
    /// ten minutes. Ten of twelve public package covers served the Roslyn compile-progress screen to
    /// anonymous visitors for over an hour after the type had compiled, and recycling could not
    /// clear it.</para>
    ///
    /// <para>So the two halves now consult the SAME authority at the moment it decides something. It
    /// is one read on one branch — not a poller, not a watchdog: when the stream and storage agree
    /// the overlay is applied exactly as before, and when they disagree the instance binds the build
    /// that actually exists instead of painting a screen about a compile that finished.</para>
    ///
    /// <para>Returns <paramref name="fromStream"/> unchanged when this host registers no query core
    /// (a unit-test hub), when storage has no node at that path, or when the read does not answer
    /// inside <see cref="NodeTypeProbeTimeout"/> — the last of which is logged, because
    /// "we could not check" and "we checked and it is compiling" must not look alike.</para>
    /// </summary>
    private static IObservable<MeshNode> ConfirmInFlightAgainstStorage(
        IMessageHub meshHub, string nodeType, MeshNode fromStream, string instancePath, ILogger? logger)
    {
        var reRead = AuthoritativeTypeRead(meshHub, nodeType);
        if (reRead is null)
            return Observable.Return(fromStream);

        return reRead()
            .Take(1)
            // Same budget as the existence probe, because it is the same shape: one lookup on
            // the activation path. Not a new number to tune — this read is EXTRA evidence on a
            // branch that already has a graceful sink, so it must never become a second way for
            // an activation to hang. Failing to confirm costs the pre-#2409 behaviour.
            .Timeout(NodeTypeProbeTimeout)
            .Select(authoritative =>
            {
                var chosen = PreferAuthoritative(fromStream, authoritative);
                if (!ReferenceEquals(chosen, fromStream)
                    && !IsCompileInFlight(chosen, meshHub.JsonSerializerOptions))
                    logger?.LogInformation(
                        "EnrichWithNodeType: the mesh-hub mirror reported '{NodeType}' still compiling, but "
                        + "storage reports a settled build (version {Version}) — binding the settled state for "
                        + "'{InstancePath}' instead of the compile-progress overlay",
                        nodeType, chosen.Version, instancePath);
                return chosen;
            })
            .Catch((Exception ex) =>
            {
                logger?.LogWarning(ex,
                    "EnrichWithNodeType: could not confirm '{NodeType}' against storage before overlaying "
                    + "'{InstancePath}' — falling back to the stream's in-flight state",
                    nodeType, instancePath);
                return Observable.Return(fromStream);
            });
    }

    /// <summary>
    /// The decision <see cref="ConfirmInFlightAgainstStorage"/> makes, split out so the contract is
    /// unit-testable without a mesh (<c>OverlayAuthorityPreferenceTest</c>) — the same shape
    /// <see cref="IsCompileSettled"/> uses.
    ///
    /// <para>Returns the node the activation should bind: the AUTHORITATIVE (storage) read when there
    /// is one, otherwise the stream's own snapshot. Absence of an authoritative answer is not
    /// evidence — a path storage has no row for keeps the stream's value.</para>
    ///
    /// <para>🚨 <c>HubConfiguration</c> is <c>[JsonIgnore, NotMapped]</c> and every storage boundary
    /// strips it, so its absence on a storage row is the READ's blind spot, never information about
    /// the type. It is carried across from the stream snapshot — without that, preferring the
    /// storage node would silently strip a static-provider type of the delegate that IS its whole
    /// configuration, and the instance would bind the bare default chain and lose every area.</para>
    /// </summary>
    internal static MeshNode PreferAuthoritative(MeshNode fromStream, MeshNode? authoritative)
    {
        if (authoritative is null)
            return fromStream;
        return authoritative.HubConfiguration is null && fromStream.HubConfiguration is not null
            ? authoritative with { HubConfiguration = fromStream.HubConfiguration }
            : authoritative;
    }

    /// <summary>
    /// Terminal-state predicate for the FIRST compile wait in <see cref="BuildSlowPath"/>: decides
    /// whether an emission on the NodeType's stream is a state the instance may bind its
    /// <c>HubConfiguration</c> to, or one the wait must sit past.
    ///
    /// <para>🚨 <b>Read the definition the way its CONSUMER reads it.</b> Every clause here used to
    /// pattern-match <c>typeNode.Content is NodeTypeDefinition</c> — a CLR type test — while
    /// <see cref="ApplyStreamResult"/>, which acts on whatever this admits, reads the same node with
    /// <see cref="MeshNodeContentExtensions.ContentAs{T}"/>, which also recovers a
    /// <see cref="JsonElement"/> / <c>JsonNode</c> / same-short-named foreign type. Those two
    /// disagree exactly when the mirror holds Content in an UN-MATERIALIZED JSON shape — the normal
    /// shape for a node that just crossed a sync stream or was just created (see
    /// <c>ContentAs</c>'s own remarks: "a freshly created node's own stream carries it in that
    /// shape until the materialization pipeline re-types it"). In that state every guard below was
    /// skipped and the old trailing <c>|| Content is not NodeTypeDefinition</c> escape — meant for
    /// "this path holds something that is not a NodeType at all" — admitted the emission as
    /// SETTLED. <see cref="ApplyStreamResult"/> then deserialized the very same node successfully
    /// and acted on a state this gate exists to reject: a pre-compile snapshot
    /// (<c>CompilationStatus</c> null/Unknown) routes to the no-node-configuration branch, so the
    /// instance hub binds the mesh DEFAULT configuration for the grain's WHOLE lifetime (enrichment
    /// binds once and never re-observes) — the NodeType's real areas, and a broken type's
    /// compilation-error overlay, can then never appear on the instance's page. A Pending/Compiling
    /// snapshot is frozen on the same one-way ticket.</para>
    ///
    /// <para>So the escape now means what it says: <c>ContentAs</c> could not produce a
    /// <see cref="NodeTypeDefinition"/> at all. Split out (like <see cref="IsRecompileSettled"/>) so
    /// the contract is unit-testable without a mesh — <c>CompileSettlePredicateTest</c>.</para>
    /// </summary>
    internal static bool IsCompileSettled(MeshNode typeNode, JsonSerializerOptions options)
    {
        var def = typeNode.ContentAs<NodeTypeDefinition>(options);

        // Not a NodeTypeDefinition in ANY readable shape — a plain node at a path used as a type.
        // Nothing to wait for; ApplyStreamResult applies the default config deliberately.
        if (def is null)
            return true;

        // 🚨 Never SNAP an in-flight compile. A dynamic NodeType mid-recompile
        // (Pending/Compiling) still carries its PREVIOUS HubConfiguration + the
        // OLD LatestAssemblyPath, so the "has a usable config" clause below would
        // match the transitional state — and the Take(1) would freeze the instance
        // hub onto that stale/overlay config for its whole lifetime (it never
        // re-enriches). This was the rbuergi/CatBond/AtlanticBond symptom: the
        // framework-stale self-heal flips Ok→Pending→Compiling→Ok, an instance
        // activating mid-cycle snapped the Compiling state, and ApplyStreamResult
        // overlaid it (status≠Ok skips the framework-stale self-heal branch and
        // falls to the bare "Compilation failed" overlay). Wait for a terminal
        // state. A settled Ok-with-stale-framework is still allowed through
        // (status==Ok) so ApplyStreamResult's framework-stale self-heal can run.
        if (def.CompilationStatus is CompilationStatus.Pending or CompilationStatus.Compiling)
            return false;

        // Static-provider terminal: HubConfiguration pre-populated AND assembly coordinates present.
        if (typeNode.HubConfiguration != null && !string.IsNullOrEmpty(def.LatestAssemblyPath))
            return true;

        // No-compile-coming short-circuit. Mirrors the kickoff's skip condition in
        // InstallCompileWatcher: when the NodeType has no source code anywhere to compile (no
        // Configuration string, no HubConfiguration string, no Sources list) AND no settled compile
        // state, no Pending will ever fire. Without this branch the slow-path would wait out the
        // full SlowPathTimeout for a transition that's not coming. Test-seeded NodeTypes
        // (CreatableTypesIntegrationTest) hit this routinely.
        //
        // The typeNode's HubConfiguration delegate doesn't round-trip through the synced stream, so
        // we can't gate on it here — gate on "no source data" + "no settled compile" instead.
        if (def.CompilationStatus is null or CompilationStatus.Unknown
            && string.IsNullOrEmpty(def.LatestAssemblyCollection)
            && string.IsNullOrEmpty(def.LatestAssemblyPath)
            && string.IsNullOrWhiteSpace(def.Configuration)
            && string.IsNullOrWhiteSpace(def.HubConfiguration)
            && (def.Sources is null || def.Sources.Count == 0))
            return true;

        // Settled compile — Ok with assembly fields, Error, or Unavailable. The kickoff has flipped
        // Pending and the activity is driving the transition. Admitting anything else here would
        // snap a pre-compile null/Unknown emission and bind every per-instance hub to default
        // config before the assembly even exists. Unavailable is terminal too: a driver already
        // gave up determining the state, so waiting the full no-progress budget would only delay
        // the (correct, retry-flavoured) overlay.
        return (def.CompilationStatus == CompilationStatus.Ok
                   && !string.IsNullOrEmpty(def.LatestAssemblyCollection)
                   && !string.IsNullOrEmpty(def.LatestAssemblyPath))
               || def.CompilationStatus is CompilationStatus.Error or CompilationStatus.Unavailable;
    }

    /// <summary>
    /// Wait for a NodeType's compile to reach a SETTLED terminal state (emitted by
    /// <paramref name="settled"/>) WITHOUT cutting short a compile that is genuinely
    /// in flight — the fresh-pod wedge fix.
    ///
    /// <para>Two-phase bound:
    /// <list type="bullet">
    ///   <item><b>Phase A — nothing compiling yet.</b> Bounded by
    ///     <paramref name="noProgressBudget"/>: a terminal state ends the wait; if the
    ///     budget elapses with NO compile ever going in flight the type is genuinely
    ///     stuck/misconfigured → OnError, and the caller overlays the diagnostic (the
    ///     graceful sink).</item>
    ///   <item><b>Phase B — a compile IS in flight (Status Pending/Compiling).</b> The
    ///     wall-clock is DISARMED; the wait is bounded by the compile FINISHING
    ///     (<see cref="NodeTypeCompilationHelpers.RunCompile"/> always writes a terminal
    ///     Ok/Error). A compile-in-progress is a WAIT, not a fault — so a cold pod
    ///     compiling many dynamic types (each queued on the Compile IoPool far past
    ///     <paramref name="noProgressBudget"/>) is never faulted-and-cached mid-compile
    ///     (the wedge that previously required a manual recycle).</item>
    /// </list></para>
    ///
    /// <para>🚨 The disarm is a LEVEL, not a one-shot edge — it lasts exactly as long as a
    /// compile is actually running, and the budget RE-ARMS the moment the type leaves
    /// Pending/Compiling without <paramref name="settled"/> accepting the result. It used to be
    /// <c>TakeUntil(compileInFlight.Take(1))</c>, which cancelled the wall clock FOREVER on the
    /// first in-flight emission. That is only sound when every terminal state satisfies
    /// <paramref name="settled"/>. It does not for the framework-stale self-heal, whose
    /// <see cref="IsRecompileSettled"/> accepts ONLY a genuinely usable build: a rebuild that ends
    /// at <c>Error</c> — a node repo's committed stale stamp whose source no longer compiles — is
    /// not an answer, no further compile is coming, and with the clock permanently disarmed
    /// NOTHING bounded the wait. The per-instance hub's enrichment then never completed and never
    /// faulted: its hub was never created, and every message routed to that node parked until the
    /// SENDER's own timeout. Measured on the installer: a package whose root is typed by such a
    /// NodeType stalled 60.3 s on its content publish (the mesh hub's RequestTimeout) and then
    /// dropped the package's binaries. A wait that ends only at someone else's timeout is a silent
    /// hang; re-arming turns it back into the graceful sink the caller can overlay.</para>
    ///
    /// <para>🚨 <b>Phase A is not a wait when the answer is already recorded — the PARKED
    /// short-circuit.</b> Phase A's premise is "a compile might still start". For a NodeType in
    /// <see cref="NodeTypeCompileParkRegistry"/>'s terminal PARKED state that premise is false by
    /// construction: parking exists precisely so the compile watcher stops dispatching Roslyn for
    /// that type, so no compile is EVER coming and the budget can only expire. Burning it is not
    /// merely wasteful — it is the memex 2026-08-10 boot failure. <c>Store/Plugin</c> parked on a
    /// source error (a node-repo <c>.cs</c> calling a framework method that had been deleted);
    /// every plugin partition root is typed by it, so each activation entered the framework-stale
    /// heal, sat out the full 60 s, and only then overlaid. The writer that triggered the
    /// activation — <c>UpdateRemote</c>'s initial-state read — bounds at 30 s, so it ALWAYS
    /// failed first with "no initial state arrived within 30s": every default-install package
    /// (Agent, Collaboration, DataModelling, Edu, Essentials, Publish) failed on every boot, and
    /// the operator's overlay blamed a build that "did not settle" rather than the compile error
    /// that had already been recorded and notified. Consulting the registry is the ORDERING fix —
    /// no bound moves, nothing is retried; a wait for an event that provably cannot occur is
    /// replaced by the answer the process already holds, so the instance reaches its overlay in
    /// ~0 ms and comfortably inside every caller's budget.</para>
    ///
    /// <para>Reactive-only: the in-flight LEVEL selects either <c>Observable.Never</c> (disarmed),
    /// the recorded parked fault (terminal), or a fresh <c>Observable.Timer</c> (armed), flattened
    /// with <c>Switch</c> so only the current one is live. <c>DistinctUntilChanged</c> is load-bearing: without it every
    /// non-in-flight emission would restart the budget, and a chatty stream would never elapse —
    /// the same silent hang by another route. <c>StartWith(false)</c> arms it at subscribe, so
    /// Phase A is unchanged. The timer never emits OnNext, so <c>Merge</c> forwards only the
    /// settled node. <paramref name="scheduler"/> is for deterministic virtual-time tests;
    /// production uses the default scheduler.</para>
    /// </summary>
    /// <param name="parkedFault">Probe for the terminal PARKED state — returns the fault to raise
    /// when <see cref="NodeTypeCompileParkRegistry"/> has already recorded this NodeType as parked,
    /// or <c>null</c> when it has not. See the "Phase A is not a wait when the answer is already
    /// recorded" remarks above.</param>
    internal static IObservable<MeshNode> WaitForCompileSettled(
        IObservable<MeshNode> typeStream,
        IObservable<MeshNode> settled,
        TimeSpan noProgressBudget,
        Func<Exception> onNoProgress,
        System.Reactive.Concurrency.IScheduler? scheduler = null,
        System.Text.Json.JsonSerializerOptions? options = null,
        TimeSpan? inFlightGrace = null,
        Func<Exception?>? parkedFault = null)
    {
        var clock = scheduler ?? System.Reactive.Concurrency.Scheduler.Default;

        // A compile is genuinely in flight for this NodeType — its terminal write is
        // guaranteed by RunCompile, so while that holds the wait is bounded by the compile
        // FINISHING, not a wall clock.
        // Read the definition through ContentAs, not a CLR type test: an un-materialized
        // (JsonElement / JsonNode) mirror snapshot is the normal shape off a sync stream, and a
        // CLR test blinds this to an in-flight compile — see IsCompileSettled's remarks.
        var opts = options ?? System.Text.Json.JsonSerializerOptions.Default;
        // `Observed` is false only for the synthetic StartWith arm: nothing has been READ yet.
        var inFlightLevel = typeStream
            .Select(t => (Node: t, InFlight: IsCompileInFlight(t, opts), Observed: true))
            .StartWithInline((Node: (MeshNode)null!, InFlight: false, Observed: false)) // armed from subscribe (Phase A)
            // only transitions restart/cancel the budget — and the FIRST read is one (see below)
            .DistinctUntilChanged(x => (x.InFlight, x.Observed));

        var noProgressDeadline = inFlightLevel
            .Select(x => x.InFlight
                ? Observable.Never<Exception>()     // disarmed while a compile runs
                // 🚨 Phase A is a WAIT only while the answer is still unknown. Deferred so the
                // park is re-read on every re-arm: a compile that fails WHILE we wait parks the
                // type on its terminal write, and the in-flight level drops to false immediately
                // after — that re-arm must take the parked branch, not start a fresh 60 s.
                // 🚨 But NEVER before the type has been read once. The park registry knows that no
                // compile is coming; it does not know whether the type still names a USABLE build,
                // and a parked type that does (the last good build after a failed N+1) is a real
                // answer `settled` accepts. On a COLD stream the first read arrives after
                // subscribe, so consulting the park on the synthetic arm faulted every activation
                // onto the compile-error overlay before that answer could arrive — and the overlay's
                // own self-heal recycles met the same fault, forever (Updates suite,
                // AFailedNewBuild_KeepsTheOldOneServing_AndSaysWhy, red on main). The first read is
                // a distinct level: by then `settled`, subscribed first, has seen it and won if it
                // accepts it, and an unaccepted read still takes the parked branch at once.
                : !x.Observed
                ? Observable.Timer(noProgressBudget, clock).Select(_ => onNoProgress())
                : Observable.Defer(() => parkedFault?.Invoke() is { } parked
                    ? Observable.Return(parked)     // already terminal — no budget to burn
                    : Observable.Timer(noProgressBudget, clock).Select(_ => onNoProgress())))
            .Switch()
            .SelectMany(Observable.Throw<MeshNode>);

        // Phase-B visibility bound: when a compile has been CONTINUOUSLY in flight for
        // inFlightGrace, emit the (unsettled — CompilationStatus Pending/Compiling, the
        // caller's discriminator) node observed at the in-flight transition so the caller
        // can settle the activation onto the compilation-in-progress overlay instead of
        // waiting silently for however long the compile queue runs. Same level/Switch
        // shape as the budget above: leaving Pending/Compiling before the grace elapses
        // cancels the timer, and `settled` racing first wins via Take(1). Off (never
        // emits) when no grace is passed — existing waits are byte-for-byte unchanged.
        var inFlightOverlay = inFlightGrace is not { } grace
            ? Observable.Never<MeshNode>()
            : inFlightLevel
                .Select(x => x.InFlight
                    ? Observable.Timer(grace, clock).Select(_ => x.Node)
                    : Observable.Never<MeshNode>())
                .Switch();

        // The deadline timer never emits OnNext (only OnError), so the values flowing through
        // Merge are the settled node and the grace-elapsed in-flight node. Take(1) then
        // unsubscribes the still-armed timers on the happy path.
        return settled.MergeInline(noProgressDeadline).MergeInline(inFlightOverlay).Take(1);
    }

    /// <summary>
    /// The PARKED probe handed to <see cref="WaitForCompileSettled"/>: reads
    /// <see cref="NodeTypeCompileParkRegistry"/> at the moment the no-progress budget would arm,
    /// and yields the terminal fault carrying the RECORDED compile error when the type is parked.
    ///
    /// <para>Re-read per call (never captured once) because a type can park while the wait is
    /// already running — the compile whose terminal Error write drops the in-flight level is the
    /// same event that parks it.</para>
    ///
    /// <para>No registry (a host without <c>AddGraph</c>, a unit-test hub) ⇒ a probe that always
    /// answers "not parked", so behaviour is exactly the pre-existing two-phase bound.</para>
    /// </summary>
    private static Func<Exception?> ParkedFaultProbe(IMessageHub meshHub, string nodeType)
    {
        var parkRegistry = meshHub.ServiceProvider.GetService<NodeTypeCompileParkRegistry>();
        if (parkRegistry is null)
            return static () => null;
        return () => parkRegistry.IsParked(nodeType)
            ? new NodeTypeParkedException(nodeType, parkRegistry.GetParkedError(nodeType))
            : null;
    }

    /// <summary>
    /// True when the NodeType node carries an in-flight compile (<see cref="CompilationStatus.Pending"/>
    /// or <see cref="CompilationStatus.Compiling"/>). Read through <c>ContentAs</c> — a cross-hub
    /// mirror snapshot is routinely un-materialized JSON, and a CLR type test would blind the
    /// caller to the in-flight state (see <see cref="IsCompileSettled"/>'s remarks). This is also
    /// the discriminator callers use to tell a grace-elapsed emission from
    /// <see cref="WaitForCompileSettled"/> apart from a settled one: every settle predicate
    /// rejects Pending/Compiling, so an in-flight node can only have come from the grace path.
    /// </summary>
    internal static bool IsCompileInFlight(MeshNode? typeNode, System.Text.Json.JsonSerializerOptions options)
        => typeNode?.ContentAs<NodeTypeDefinition>(options) is { } d
            && d.CompilationStatus is CompilationStatus.Pending or CompilationStatus.Compiling;

    /// <summary>
    /// 🚨 TOLERANCE WHILE A COMPILE IS IN FLIGHT (maintainer directive, 2026-09-12: <i>"it should
    /// all be tolerant"</i> — a page that rendered a minute ago must not go blank because its type
    /// is being rebuilt). True when the NodeType is Pending/Compiling AND its record still names a
    /// build THIS process can load (<see cref="NodeTypeCompilationHelpers.HasUsableBuild(MeshNode, NodeTypeDefinition, NodeTypeCompilationHelpers.BuildGuards?)"/>:
    /// coordinates present, compiled for the live framework identity, dependency record valid).
    ///
    /// <para>An activation that observes this state binds the LAST-GOOD build now — the
    /// <c>HasUsableBuild</c> branch of <see cref="ApplyStreamResult"/> is evaluated before any
    /// status branch, and it arms <see cref="WithStaleAssemblySelfHeal"/>, whose watcher fires when
    /// the rebuild publishes a different usable assembly path. Nothing is frozen: the instance
    /// serves the previous bytes until the new ones land, then offers (or, on a converging portal,
    /// takes) the newer build. What used to happen instead — waiting the in-flight grace, then
    /// painting the compile-progress overlay, then (when the compile ran on another process
    /// generation and never satisfied this one) the 30 s "did not settle" fallback — is the
    /// intolerant path, and it blanked every Store/Plugin instance on memex 2026-09-12 while a
    /// loadable build sat in the store the whole time.</para>
    ///
    /// <para>Deliberately NOT true for an in-flight type whose record names no loadable build
    /// (first compile, framework-stale coordinates, bytes for another identity): there is nothing
    /// to render on, and the progress overlay stays the honest answer.</para>
    /// </summary>
    internal static bool IsBindableWhileCompiling(
        MeshNode? typeNode,
        System.Text.Json.JsonSerializerOptions options,
        NodeTypeCompilationHelpers.BuildGuards? guards)
        => typeNode?.ContentAs<NodeTypeDefinition>(options) is { } d
            && d.CompilationStatus is CompilationStatus.Pending or CompilationStatus.Compiling
            && NodeTypeCompilationHelpers.HasUsableBuild(typeNode, d, guards);

    /// <summary>
    /// The FIRST-wait settle predicate of <see cref="BuildSlowPath"/>: a settled terminal state
    /// (<see cref="IsCompileSettled"/>), OR an in-flight state that still carries a loadable
    /// last-good build (<see cref="IsBindableWhileCompiling"/>). Exposed so the composition is
    /// pinned by a test on the production function rather than on a copy of it.
    /// </summary>
    internal static bool IsBindableOrSettled(
        MeshNode typeNode,
        System.Text.Json.JsonSerializerOptions options,
        NodeTypeCompilationHelpers.BuildGuards? guards)
        => IsCompileSettled(typeNode, options) || IsBindableWhileCompiling(typeNode, options, guards);

    /// <summary>
    /// Whether an emission the first wait handed back must be routed to the compile-progress
    /// overlay (after the storage confirmation) rather than bound: in flight AND nothing loadable
    /// to bind. The bindable in-flight case goes to <see cref="ApplyStreamResult"/> like a settled
    /// one — see <see cref="IsBindableWhileCompiling"/>.
    /// </summary>
    internal static bool RoutesToInFlightOverlay(
        MeshNode typeNode,
        System.Text.Json.JsonSerializerOptions options,
        NodeTypeCompilationHelpers.BuildGuards? guards)
        => IsCompileInFlight(typeNode, options) && !IsBindableWhileCompiling(typeNode, options, guards);

    /// <summary>
    /// Bounded recursion on the per-NodeType compile self-heal loop. The hot
    /// path triggers ONE Pending flip when the persisted assembly reference
    /// doesn't resolve through <see cref="IAssemblyStore"/>; if the recompile
    /// also misses, we stop bouncing and fall back to default config (or the
    /// error overlay) so a compile that is genuinely broken doesn't trap
    /// every activation in a Pending → Compiling → Ok → still-missing cycle.
    /// </summary>
    private const int MaxRecompileAttempts = 1;

    /// <summary>What the bind path does with a record whose build is for another framework.</summary>
    internal enum FrameworkStaleAction
    {
        /// <summary>Flip the type Pending and rebuild for the live framework — the ordinary post-roll heal.</summary>
        Recompile,

        /// <summary>The recompile budget is spent: show the framework-stale overlay and its version-gated self-heal.</summary>
        Overlay,

        /// <summary>This process is LEAVING and another generation stamped the record after it started: leave it, overlay, never recompile.</summary>
        Yield,
    }

    /// <summary>
    /// 🚨 The framework-stale decision, pure, so the contract the bind path acts on is held without
    /// a hub (the <c>StaleAssemblySelfHealWatcherTest</c> shape). <paramref name="bootedAt"/> is the
    /// registered <see cref="ProcessBootClock"/>'s instant, or null on a mesh that registered none —
    /// and null can never yield: an absent boundary is the benign side, the heal as it always was.
    /// Yield outranks the budget: a record a newer generation owns is not this process's to heal
    /// however many attempts remain, because each attempt would re-key it backwards.
    ///
    /// <para>🚨 <b>Yield needs <paramref name="leaving"/> as well as the since-boot foreign stamp.</b>
    /// A framework identity is a hash with no order, so "foreign and stamped after I booted" says
    /// only that ANOTHER generation wrote the record while this process was up — never which of the
    /// two is newer. Both ends of a mid-roll pair read it: the draining replica sees the new
    /// generation's stamp, and the SURVIVOR sees every stamp a draining replica re-keyed backwards
    /// after the survivor booted (the 34 records the census counted on memex's new replica were
    /// exactly those). Yielding on the stamp alone therefore left the survivor — the process that
    /// stays — overlaying those types as framework-stale for its whole life, with nothing left to
    /// heal them (status stays <c>Ok</c>, so no watcher recompiles). What tells the two ends apart is
    /// which one is going away: <see cref="HubLeavingExtensions.IsLeaving"/>, true from SIGTERM for
    /// the whole termination grace, the same predicate #3129 gave every sweep that touches state
    /// other generations share. A leaving process yields; the survivor heals.</para>
    /// </summary>
    internal static FrameworkStaleAction DecideFrameworkStale(
        NodeTypeDefinition judged, string liveFrameworkVersion, DateTimeOffset? bootedAt, bool leaving, int recompileAttempts)
        => DecideFrameworkStale(judged, liveFrameworkVersion, NodeTypeCompilationHelpers.LivePlatformVersion,
            bootedAt, leaving, recompileAttempts);

    /// <summary>
    /// <see cref="DecideFrameworkStale(NodeTypeDefinition, string, DateTimeOffset?, bool, int)"/>
    /// with the running platform BUILD explicit. 🚨 A record of THIS compatibility key whose floor is
    /// a NEWER platform build YIELDS unconditionally (policy platform-backwards-compatibility,
    /// <see cref="NodeTypeBuildIdentity.OwnedByANewerPlatformBuild"/>): the order is known, so the
    /// older replica never recompiles the newer one's record backwards — leaving or not. That is what
    /// keeps a mixed roll between two builds of one epoch from fighting a re-key war.
    /// </summary>
    internal static FrameworkStaleAction DecideFrameworkStale(
        NodeTypeDefinition judged, string liveFrameworkVersion, string? livePlatformVersion,
        DateTimeOffset? bootedAt, bool leaving, int recompileAttempts)
    {
        if (NodeTypeBuildIdentity.OwnedByANewerPlatformBuild(judged, liveFrameworkVersion, livePlatformVersion))
            return FrameworkStaleAction.Yield;
        if (leaving
            && bootedAt is { } boot
            && NodeTypeBuildIdentity.OwnedByANewerGeneration(judged, liveFrameworkVersion, boot))
            return FrameworkStaleAction.Yield;
        return recompileAttempts >= MaxRecompileAttempts
            ? FrameworkStaleAction.Overlay
            : FrameworkStaleAction.Recompile;
    }

    /// <summary>
    /// Decides what an activating instance BINDS, given the NodeType node the wait settled on.
    ///
    /// <para>Internal rather than private so the branch verdicts can be pinned by a test on the
    /// decision itself — the same reason <see cref="IsCompileSettled"/>,
    /// <see cref="IsRecompileSettled"/> and <see cref="PreferAuthoritative"/> are. Reaching this
    /// through <see cref="EnrichWithNodeType"/> would mean driving a real compile, so the
    /// assertion would measure the compiler's timing rather than this method's verdict — see
    /// <c>NodeTypeFirstCompileKickoffTest</c>.</para>
    /// </summary>
    internal static IObservable<MeshNode> ApplyStreamResult(
        MeshNode typeNode,
        MeshNode node,
        string nodeType,
        MeshConfiguration meshConfiguration,
        IMeshNodeCompilationService? compilationService,
        IMessageHub meshHub,
        ILogger? logger,
        int recompileAttempts = 0)
    {
        var def = typeNode.ContentAs<NodeTypeDefinition>(meshHub.JsonSerializerOptions);
        // DIAGNOSTIC: trace what activation reads
        logger?.LogInformation(
            "[ENRICH-DIAG] node={InstancePath} nodeType={NodeType} typeNode.HubConfiguration={HasHubConfig} def.Status={Status} def.LatestAssemblyCollection={Coll} def.LatestAssemblyPath={Path} def.RequestedRelease={Pin} def.LatestRelease={Latest}",
            node.Path, nodeType,
            typeNode.HubConfiguration is not null, def?.CompilationStatus,
            def?.LatestAssemblyCollection ?? "(null)", def?.LatestAssemblyPath ?? "(null)",
            def?.RequestedReleasePath ?? "(null)",
            def?.LatestReleasePath ?? "(null)");

        // Static-provider NodeType: HubConfiguration pre-populated, no Roslyn
        // compile to run. Use it directly — no reflection round-trip, no store
        // probe. The host already has the framework assembly loaded by virtue
        // of the static provider being in-process at all.
        if (typeNode.HubConfiguration != null
            && (def?.CompilationStatus is null
                || def.CompilationStatus == CompilationStatus.Unknown))
        {
            return Observable.Return(ApplyEntry(
                node, localAssemblyPath: null, typeNode.HubConfiguration,
                nodeType, meshConfiguration));
        }

        // The NodeType path does not resolve to a NodeTypeDefinition — it is a
        // plain node (or a node mis-used as a type path). There is nothing to
        // compile; emit with no node configuration so the instance still gets the mesh
        // default chain from MeshNodeHubFactory (and is usable and queryable), rather
        // than overlaying a (false) compilation error.
        if (def is null)
            return Observable.Return(node);

        // ── #2820 — THE EXECUTE-TIME INTERLOCK. ────────────────────────────────────────────────
        // Placed HERE, above every branch that resolves an assembly, because this is the single
        // act that ARMS a NodeType: everything the compiled code can do — its handlers, its
        // layout areas, its WithInitialization watchers, its writes — reaches the mesh through the
        // per-instance hub that MonolithRoutingService / MessageHubGrain build from the
        // HubConfiguration those branches bind. One check above them covers the pinned-release
        // branch, the hot activation path and the legacy fallbacks at once; a check inside only
        // some of them would make the gap LOOK closed, which is worse than none.
        //
        // 🚨 It refuses ONE state — AdoptionRefused, where the bundle NAMED the sources it was
        // built from and they are not this mesh's. AdoptedUnverified (a legacy bundle with no
        // fingerprint) is PERMITTED, deliberately: unknown is not proven-stale, and refusing it
        // would park every legacy type — see NodeTypeExecutionGate.
        //
        // On a mesh that can compile locally this branch is mostly unreachable by design:
        // ApplyAdoptedSourceStamp already clears the assembly coordinates on refusal, so
        // HasUsableBuild is false and the ABI-stale / bytes-missing branches below take over. The
        // state this gate actually catches is the one that refusal deliberately LEAVES SERVING —
        // a Modules:RequirePrebuilt mesh, where clearing the coordinates would strand the type
        // with no assembly at all and only a human rebake can replace them — plus the window
        // between PrebuiltAssemblySeeder.Seed stamping the coordinates and the owner judging them.
        if (NodeTypeExecutionGate.Evaluate(def) is BuildExecutionVerdict.Refused)
        {
            var summary = NodeTypeExecutionGate.RefusalSummary(nodeType, def);
            // Critical only where nothing this process does will change the verdict (a mesh that takes
            // prebuilt bundles only). Where the mesh compiles, the refusal already asked for the
            // compile that ends it: a Warning (NodeTypeExecutionGate.RefusalLogLevel, #10182). Full
            // level ONCE per type and refusal: the next instance of the same type meets the same
            // refusal, which is not a new fact. The mode is part of the key, because a reloaded
            // Modules:RequirePrebuilt changes what the refusal means.
            var canCompileLocally = !PrebuiltAssemblySeeder.RequirePrebuilt(meshHub.ServiceProvider);
            var firstRefusal = meshHub.ServiceProvider.GetService<NodeTypeAdoptionRefusalLog>()
                ?.FirstRefusedBuild(
                    canCompileLocally ? "EnrichWithNodeType" : "EnrichWithNodeType/RequirePrebuilt",
                    nodeType, def) ?? true;
            logger?.Log(
                firstRefusal ? NodeTypeExecutionGate.RefusalLogLevel(canCompileLocally) : LogLevel.Information,
                "EnrichWithNodeType: {Summary} Instance '{InstancePath}' is NOT being armed with "
                + "those bytes; it serves the refusal overlay instead. {Recovery}",
                summary, node.Path,
                canCompileLocally ? NodeTypeExecutionGate.RecoveryHealedHere : NodeTypeExecutionGate.RecoveryVerb);
            return Observable.Return(
                WithOverlaySelfHeal(
                    WithExecutionRefusedOverlay(
                        node, nodeType, summary,
                        NodeTypeExecutionGate.Fingerprints(def),
                        def.LastCompilationActivityPath),
                    meshHub, nodeType, typeNode.Version, logger));
        }

        // NodeTypeDefinition with no compile lifecycle attached and no
        // HubConfiguration: a test-seeded type definition (or any framework
        // type that won't be Roslyn-compiled). No node configuration to resolve — the
        // factory's default node chain alone lets per-instance hubs activate without
        // waiting on a compile that will never start.
        if ((def.CompilationStatus is null
                || def.CompilationStatus == CompilationStatus.Unknown)
            && typeNode.HubConfiguration is null)
        {
            // 🚨 #3006 — "a compile that will never start" is NOT the same state as "a compile
            // that has not been KICKED OFF yet", and an absent CompilationStatus is all these two
            // have in common. A NodeType loaded from a repo / JSON carries no status until
            // InstallCompileWatcher's first-build kickoff stamps Pending; an instance that
            // activates inside that window used to fall straight through here.
            //
            // What falling through costs is not a slower first paint — it is PERMANENT. The node
            // is returned with HubConfiguration still null, so MeshNodeHubFactory composes
            // MeshConfiguration.DefaultNodeHubConfiguration (Overview/Thumbnail/Settings/Search
            // and nothing type-specific) and the grain is bound to it for its whole lifetime:
            // EnrichWithNodeType short-circuits at the top once HubConfiguration is set, and
            // NodeTypeRebindWatcher recycles only on a change of the INSTANCE's own NodeType —
            // never on a compile transition, and it bails outright on a null config anyway. This
            // branch also returned UNWRAPPED by WithOverlaySelfHeal, unlike every sibling branch,
            // so nothing recycled the instance when the build later settled.
            //
            // 🚨 And it is the SAME configuration build that carries the areas. A NodeType's
            // `configuration` is ONE expression — e.g. PandasExplorer's
            // `config.WithContentType<PandasExplorer>().AddLayout(… WithDefaultArea("Explorer"))`
            // — so an instance that bound it has BOTH the content type and the renderers, and one
            // that did not has NEITHER. Re-typing the content afterwards (#2952) adds no renderer;
            // the area-not-found half needs this cure, which is why #2952 deliberately left it out.
            //
            // So: a type that PARTICIPATES in compilation and is on a mesh that can actually run
            // one takes the in-flight path instead — a live compile-progress page whose catch-all
            // renderer answers every area (rather than the TERMINAL area-not-found verdict, where
            // the transient compile-progress promise is the true one), wrapped by
            // WithOverlaySelfHeal so the instance recycles onto the real configuration the moment
            // the build lands.
            //
            // 🚨 The compilationService null-check is not belt-and-braces, it is the other half of
            // the correctness argument: a test-seeded NodeType that carries a Configuration string
            // on a mesh with NO IMeshNodeCompilationService must NOT be parked on a progress page
            // for a build that will never run. There the old behaviour is right and is kept.
            if (compilationService is not null
                && NodeTypeDefinition.ParticipatesInCompilation(def))
            {
                logger?.LogInformation(
                    "EnrichWithNodeType: NodeType '{NodeType}' has source to build but no compile "
                    + "state recorded yet — its first-build kickoff has not stamped Pending. "
                    + "Instance '{InstancePath}' serves the compile-progress overlay and self-heals "
                    + "onto the real configuration when the build lands, instead of binding the "
                    + "mesh default configuration for the rest of the grain's life.",
                    nodeType, node.Path);
                return WithCompilationInProgressOverlay(node, nodeType, typeNode, meshHub, logger);
            }

            return Observable.Return(node);
        }

        // Pinned release: when NodeTypeDefinition.RequestedReleasePath is set,
        // every per-instance hub MUST load the pinned Release's assembly, not
        // the NodeType's latest. Read the Release MeshNode via
        // workspace.GetMeshNodeStream — uniform single-path API that auto-
        // dispatches own → local collection → remote. Resolve the bytes via
        // IAssemblyStore.TryGetAssemblyPath(release.NodeTypePath, version) so
        // the cross-silo coordinates land in the local cache regardless of
        // which silo originally produced the compile. Symmetric with
        // NodeTypeContractHandler's pinned-release branch.
        // Repro: CodeEditRecompileTest.NodeType_RequestedReleasePath_PinsToHistoricalRelease.
        if (!string.IsNullOrEmpty(def.RequestedReleasePath) && compilationService is not null)
        {
            var requestedReleasePath = def.RequestedReleasePath!;
            return meshHub.GetWorkspace().GetMeshNodeStream(requestedReleasePath)
                .Take(1)
                .SelectMany(releaseNode =>
                {
                    if (releaseNode?.Content is not NodeTypeRelease release)
                    {
                        logger?.LogWarning(
                            "EnrichWithNodeType: pinned release {ReleasePath} for {NodeType} could not be resolved",
                            requestedReleasePath, nodeType);
                        // Version-gated self-heal (typeNode.Version): the type's
                        // LATEST build may already be usable while the pin is
                        // broken — without the gate the watcher would fire on
                        // the replayed current state and hot-loop the recycle.
                        // 🚨 A release that doesn't RESOLVE is a lookup miss, not a
                        // compile failure — the source was never in question. Say so,
                        // instead of sending the author off to "correct the code".
                        var (unresolvedIntro, unresolvedCta, unresolvedGuidance) =
                            OverlayCopy(OverlayCause.AssemblyUnavailable);
                        return Observable.Return(
                            WithOverlaySelfHeal(
                                WithCompilationErrorOverlay(node, nodeType,
                                    $"Pinned release '{requestedReleasePath}' for '{nodeType}' could not be resolved.",
                                    guidance: unresolvedGuidance,
                                    intro: unresolvedIntro,
                                    callToAction: unresolvedCta,
                                    activityPath: def.LastCompilationActivityPath),
                                meshHub, nodeType, typeNode.Version, logger));
                    }
                    // 🚨 ADOPT-TIME IDENTITY GATE (#3472). A release RECORDS the framework it
                    // was built for and, until now, nothing read it: this branch resolved by
                    // AssemblyStoreVersion and loaded whatever came back — ahead of the
                    // HasUsableBuild gate that guards its non-pinned sibling a few lines below,
                    // and this is the most directly armed of the six such paths (it configures a
                    // live per-instance hub). Bytes from another framework generation would fail
                    // as a TypeLoadException inside a collectible ALC, which the loader records as
                    // an EMPTY configuration list — and a hub resolves its configuration exactly
                    // once, so that instance serves "Area not found" for its whole lifetime.
                    //
                    // The answer is the one an unresolvable pin already gets: the assembly for
                    // THIS framework is not available. Nothing is wrong with the source, so the
                    // AssemblyUnavailable copy is right, and the overlay self-heals on a version
                    // advance exactly as its siblings do. On a store whose key carries the
                    // framework tag this is where the pin lands today anyway; what changes is
                    // that the operator is told which two identities disagree.
                    // 🚨 Decided from the release's ARTIFACT links (NodeTypeBuildIdentity.
                    // PinnedReleaseRefusal), never from NodeTypeRelease.FrameworkVersion — the
                    // assembly VERSION string that #3472 compared to the identity hash, refusing
                    // every pin on every mesh. A release predating artifact links is admitted
                    // UNVERIFIED, like a legacy bundle.
                    if (NodeTypeBuildIdentity.PinnedReleaseRefusal(
                            release, NodeTypeCompilationHelpers.FrameworkVersion,
                            ReleaseArchitecture.Live) is { } pinnedRefusal)
                    {
                        logger?.LogError(
                            "EnrichWithNodeType: pinned release {ReleasePath} for {NodeType}, instance "
                            + "'{InstancePath}': {Refusal}",
                            requestedReleasePath, nodeType, node.Path, pinnedRefusal);
                        var (foreignIntro, foreignCta, foreignGuidance) =
                            OverlayCopy(OverlayCause.AssemblyUnavailable);
                        return Observable.Return(
                            WithOverlaySelfHeal(
                                WithCompilationErrorOverlay(node, nodeType,
                                    $"Pinned release '{requestedReleasePath}': {pinnedRefusal}",
                                    guidance: foreignGuidance,
                                    intro: foreignIntro,
                                    callToAction: foreignCta,
                                    activityPath: def.LastCompilationActivityPath),
                                meshHub, nodeType, typeNode.Version, logger));
                    }
                    if (NodeTypeBuildIdentity.IsPinnedReleaseUnverified(release))
                        logger?.LogWarning(
                            "EnrichWithNodeType: pinned release {ReleasePath} for {NodeType} predates artifact "
                            + "links and states no framework identity — adopting it UNVERIFIED for instance "
                            + "'{InstancePath}' (this process is {LiveFramework}). Re-release to record the identity.",
                            requestedReleasePath, nodeType, node.Path, NodeTypeCompilationHelpers.FrameworkVersion);
                    // Use the persisted integer version the IAssemblyStore.Put used,
                    // not a parse of the display Version string.
                    var releaseVersion = release.AssemblyStoreVersion ?? 0;
                    // The release names its own content path: a pinned (rolled-back) release
                    // resolves to ITS bytes, never to a newer build sharing the version key.
                    return ResolveAssembly(
                            meshHub, release.AssemblyCollection, release.NodeTypePath, releaseVersion,
                            release.AssemblyContentPath, logger: logger)
                        .SelectMany(localPath =>
                        {
                            if (string.IsNullOrEmpty(localPath))
                            {
                                // Pinned release's assembly is missing — same
                                // root-cause envelope as the hot path above
                                // (cold store, force-deleted blob, polluted
                                // seed). Recompile the parent NodeType so a
                                // fresh assembly lands; on retry, if the user
                                // still has RequestedReleasePath set, we'll
                                // resolve THAT release's denormalised
                                // (Collection, ContentPath, Version) — if the
                                // store still misses, fall back to the error
                                // overlay so the operator sees a real
                                // diagnostic instead of a silent default.
                                if (recompileAttempts >= MaxRecompileAttempts)
                                {
                                    logger?.LogWarning(
                                        "EnrichWithNodeType: pinned release {ReleasePath} bytes still not found in store after {Attempts} recompile attempt(s) (collection={Coll}, version={Version})",
                                        requestedReleasePath, recompileAttempts, release.AssemblyCollection, releaseVersion);
                                    // Version-gated self-heal — same rationale as
                                    // the unresolved-pin overlay above: the latest
                                    // build may satisfy HasUsableBuild right now,
                                    // so only a Version ADVANCE may recycle.
                                    var (missIntro, missCta, missGuidance) =
                                        OverlayCopy(OverlayCause.AssemblyUnavailable);
                                    return Observable.Return(
                                        WithOverlaySelfHeal(
                                            WithCompilationErrorOverlay(node, nodeType,
                                                $"Pinned release '{requestedReleasePath}' assembly not found in store.",
                                                guidance: missGuidance,
                                                intro: missIntro,
                                                callToAction: missCta,
                                                activityPath: def.LastCompilationActivityPath),
                                            meshHub, nodeType, typeNode.Version, logger));
                                }
                                return TriggerRecompileAndRetry(
                                    node, nodeType, meshConfiguration, compilationService, meshHub,
                                    logger, recompileAttempts,
                                    reason: $"pinned release '{requestedReleasePath}' bytes missing from store (collection={release.AssemblyCollection}, version={releaseVersion})",
                                    staleVersion: typeNode.Version);
                            }
                            var pinnedBytes = $"pinned release '{requestedReleasePath}', "
                                + $"collection={release.AssemblyCollection}, version={releaseVersion}";
                            return compilationService.GetConfigurationsFromExistingAssembly(localPath!, nodeType)
                                .Take(1)
                                .Select(result => (Result: result, Fault: (string?)null, BelowFloor: (DependencyFloorUnmetException?)null))
                                .Catch<(NodeCompilationResult? Result, string? Fault, DependencyFloorUnmetException? BelowFloor), Exception>(ex =>
                                    Observable.Return(ExtractionFault(ex)))
                                .SelectMany(extraction =>
                                {
                                    // 🚨 #6195 — the same as the hot path: below the floor, no
                                    // recompile can help this replica.
                                    if (extraction.BelowFloor is { } belowFloor)
                                        return RefuseBelowDependencyFloor(
                                            node, nodeType, typeNode, def, meshHub, logger, pinnedBytes, belowFloor);
                                    // 🚨 #4471 — the same refusal as the hot path: a pinned
                                    // release whose bytes do not load is a diagnosis, never the
                                    // default configuration bound for the grain's life.
                                    if ((extraction.Fault ?? UnloadableBuildDetail(extraction.Result)) is { } unloadable)
                                        return RefuseUnloadableBind(
                                            node, nodeType, typeNode, def, meshConfiguration,
                                            compilationService, meshHub, logger, recompileAttempts,
                                            pinnedBytes, unloadable);
                                    var matching = extraction.Result!.NodeTypeConfigurations
                                        .FirstOrDefault(c =>
                                            string.Equals(c.NodeType, nodeType, StringComparison.OrdinalIgnoreCase))
                                        ?? extraction.Result.NodeTypeConfigurations.FirstOrDefault();
                                    return Observable.Return(ApplyEntry(
                                        node, localPath, matching?.HubConfiguration,
                                        nodeType, meshConfiguration));
                                });
                        });
                });
        }

        if (NodeTypeCompilationHelpers.HasUsableBuild(
                typeNode, def, NodeTypeCompilationHelpers.GuardsOf(meshHub)))
        {
            // Hot path for activating per-instance hubs: the NodeType has a
            // usable compile (LatestAssembly{Collection,Path} populated AND
            // CompiledFrameworkVersion matches the current framework). Resolve
            // the local file via IAssemblyStore and load configurations from
            // the existing DLL via reflection — do NOT call
            // CompileAndGetConfigurations, which re-enters the SyncedQuery
            // source-discovery pipeline. Under concurrent activation that
            // path stalls and every per-instance hub overlays a
            // compilation-error fallback (CodeEditRecompileTest symptom).
            //
            // Status may be Error (a subsequent compile failed after a prior
            // successful one — e.g. ALC-locked v{N}.dll during cross-test
            // re-write, or a polluted seed JSON). HasUsableBuild deliberately
            // ignores Status: assembly fields + framework match are only set
            // by a SUCCESSFUL compile write-back, so the bytes the store
            // points at are valid. If the store has since lost them,
            // TriggerRecompileAndRetry kicks a fresh compile below.
            var compileVersion = def.LastCompiledVersion ?? typeNode.Version;
            return ResolveAssembly(meshHub, def.LatestAssemblyCollection, typeNode.Path, compileVersion,
                    def.LatestAssemblyPath, def.LatestAssemblyMvid, logger)
                .SelectMany(localPath =>
                {
                    if (string.IsNullOrEmpty(localPath))
                    {
                        // Persisted Status=Ok with assembly fields, but the
                        // IAssemblyStore doesn't have the bytes. Causes range
                        // from a wiped per-process FileSystemAssemblyStore
                        // (cold dev process, OS temp-dir cleanup), to a
                        // polluted seed JSON (a previous run baked Status=Ok
                        // into the file before the assembly was uploaded), to
                        // a blob-store object that was force-deleted. Don't
                        // strand the activation with default config — trigger
                        // a fresh compile and pick up the new terminal state.
                        if (recompileAttempts >= MaxRecompileAttempts)
                        {
                            logger?.LogWarning(
                                "EnrichWithNodeType: latest assembly for {NodeType} still not found in store after {Attempts} recompile attempt(s) (collection={Coll}, version={Version}) — overlaying the assembly-unavailable diagnosis",
                                nodeType, recompileAttempts, def.LatestAssemblyCollection, compileVersion);
                            // 🚨 #3934 CLAUSE 4 — A DIAGNOSIS, NEVER A SILENT DEFAULT.
                            // This branch used to bind the DEFAULT configuration here: the
                            // instance activated, served the generic areas, and every area the
                            // type declares was simply absent. Measured on memex 2026-09-10,
                            // that is what a reader saw at /Posts/SavThankYou — an HTTP 200
                            // rendering "Area not found" for Preview, Write and PostCard, while
                            // the NodeType's own record read compilationStatus: Ok. There is
                            // nothing in that page, in the node, or in a recycle that names the
                            // cause, which is why it cost a day.
                            //
                            // The state is EXACTLY the one the pinned-release branch above
                            // already overlays — a build is recorded, and this process cannot
                            // resolve its bytes — so it takes the same OverlayCause and the same
                            // self-heal. It also keeps the fail-fast contract the old comment
                            // was protecting: WithCompilationErrorOverlay Sets an
                            // UnhandledMessageNack, so a typed request the missing assembly
                            // would have handled gets a terminal DeliveryFailure naming this
                            // NodeType instead of parking — strictly better than the bare
                            // default config, which Ignores it.
                            //
                            // The version gate on the self-heal stays MANDATORY: HasUsableBuild
                            // is already TRUE in this state (only the byte resolution missed),
                            // so an ungated watcher would fire on the replayed current state and
                            // hot-loop the recycle. Gated, the instance self-recycles once per
                            // NodeType write — when the compile eventually lands on this pod,
                            // re-enrichment resolves the bytes and heals.
                            var (storeMissIntro, storeMissCta, storeMissGuidance) =
                                OverlayCopy(OverlayCause.AssemblyUnavailable);
                            return Observable.Return(
                                WithOverlaySelfHeal(
                                    WithCompilationErrorOverlay(node, nodeType,
                                        $"The compiled assembly for '{nodeType}' is recorded "
                                        + $"(collection={def.LatestAssemblyCollection}, "
                                        + $"version={compileVersion}) but could not be resolved in "
                                        + "this process's assembly store.",
                                        guidance: storeMissGuidance,
                                        intro: storeMissIntro,
                                        callToAction: storeMissCta,
                                        activityPath: def.LastCompilationActivityPath),
                                    meshHub, nodeType, typeNode.Version, logger));
                        }
                        return TriggerRecompileAndRetry(
                            node, nodeType, meshConfiguration, compilationService, meshHub,
                            logger, recompileAttempts,
                            reason: $"latest assembly for '{nodeType}' missing from store (collection={def.LatestAssemblyCollection}, version={compileVersion})",
                            staleVersion: typeNode.Version);
                    }
                    // 🚨 EVERY return below binds THIS assembly for the grain's lifetime, so each
                    // one arms the stale-assembly watcher: the healthy binding is the one the
                    // deploy of 2026-08-12 left executing old code, precisely because it was the
                    // branch that succeeded and therefore had nothing watching it. See
                    // WithStaleAssemblySelfHeal for why the gate is the published assembly path
                    // and not the node version.
                    var boundAssembly = def.LatestAssemblyPath;
                    // 🚨 The IDENTITY of the bytes about to be bound, read ONCE per activation
                    // (metadata only, nothing loaded) — the half the path cannot supply, and the
                    // only thing that makes "compiled Ok" checkable against what is served (#2471).
                    // Taken here rather than inside the watcher because the mismatch is true AT
                    // BIND TIME: there is no later publication to wait for, which is exactly why a
                    // publication-driven watcher stayed silent while memex served old code.
                    var boundMvid = ServedBuildIdentity.OfFile(localPath);

                    // 🚨 #2471, the SAME-PATH half, healed where it is FIRST true. The path is a
                    // store key resolved through a per-pod local cache, so the bytes behind it can
                    // differ from the bytes the type published — and once BOUND, nothing downstream
                    // can fix it: the banner is report-only ("a recycle re-binds the same local
                    // copy"), and the served instance splits the type family across two collectible
                    // assemblies, degrading every cross-hub read of its content (As<T> case 3 — the
                    // 2026-08-31 paid-fulfilment outage: StoreContent, all TierContent and the
                    // order degraded in one run, the fulfilment watcher never fired). So a
                    // mismatch is REFUSED here, before the bind, by the same bounded machinery the
                    // bytes-missing sibling uses: a fresh compile mints new bytes AND a new
                    // published MVID, and the retry re-enriches against them. On exhaustion the
                    // activation falls through to today's bind-and-banner — degraded but
                    // functional beats parked.
                    if (ShouldRefuseStaleBind(def.LatestAssemblyMvid, boundMvid, nodeType, recompileAttempts))
                        return TriggerRecompileAndRetry(
                            node, nodeType, meshConfiguration, compilationService, meshHub,
                            logger, recompileAttempts,
                            reason: "served bytes are not the published build ("
                                + ServedBuildIdentity.Mismatch(def.LatestAssemblyMvid, boundMvid, nodeType)
                                + ") — refusing the stale bind (#2471)",
                            staleVersion: typeNode.Version);

                    if (compilationService is null)
                        return Observable.Return(WithStaleAssemblySelfHeal(
                            ApplyEntry(node, localPath, hubConfig: null, nodeType, meshConfiguration),
                            meshHub, nodeType, boundAssembly, meshConfiguration, logger,
                            def.LatestAssemblyMvid, boundMvid));

                    var latestBytes = $"collection={def.LatestAssemblyCollection}, "
                        + $"version={compileVersion}, path={boundAssembly}";
                    return compilationService.GetConfigurationsFromExistingAssembly(localPath!, nodeType)
                        .Take(1)
                        // A fault of the extraction itself is the same verdict as a result that
                        // records no location: the recorded build gave this process nothing to bind.
                        .Select(result => (Result: result, Fault: (string?)null, BelowFloor: (DependencyFloorUnmetException?)null))
                        .Catch<(NodeCompilationResult? Result, string? Fault, DependencyFloorUnmetException? BelowFloor), Exception>(ex =>
                            Observable.Return(ExtractionFault(ex)))
                        .SelectMany(extraction =>
                        {
                            // 🚨 #6195 — THIS replica is below the package's floor: no recompile
                            // can change that, so never request one. See RefuseBelowDependencyFloor.
                            if (extraction.BelowFloor is { } belowFloor)
                                return RefuseBelowDependencyFloor(
                                    node, nodeType, typeNode, def, meshHub, logger, latestBytes, belowFloor);
                            // 🚨 #4471 — never the silent default: see RefuseUnloadableBind.
                            if ((extraction.Fault ?? UnloadableBuildDetail(extraction.Result)) is { } unloadable)
                                return RefuseUnloadableBind(
                                    node, nodeType, typeNode, def, meshConfiguration,
                                    compilationService, meshHub, logger, recompileAttempts,
                                    latestBytes, unloadable);
                            var matching = extraction.Result!.NodeTypeConfigurations
                                .FirstOrDefault(c =>
                                    string.Equals(c.NodeType, nodeType, StringComparison.OrdinalIgnoreCase))
                                ?? extraction.Result.NodeTypeConfigurations.FirstOrDefault();
                            return Observable.Return(WithStaleAssemblySelfHeal(
                                ApplyEntry(
                                    node, localPath, matching?.HubConfiguration,
                                    nodeType, meshConfiguration),
                                meshHub, nodeType, boundAssembly, meshConfiguration, logger,
                                def.LatestAssemblyMvid, boundMvid));
                        });
                });
        }

        // HasUsableBuild was false. Before overlaying an error, distinguish the
        // framework-stale sub-case: the assembly fields ARE populated, so the
        // ONLY HasUsableBuild condition that failed is the
        // CompiledFrameworkVersion == FrameworkVersion equality — i.e. the DLL
        // was built against a PREVIOUS MeshWeaver build (a redeploy changed the
        // FrameworkVersion hash). The bytes are ABI-incompatible, not absent.
        // This is the exact analogue of the "bytes missing from store" self-heal
        // in the HasUsableBuild==true branch above: flip the NodeType to Pending
        // so the compile watcher rebuilds it under SYSTEM identity (no inbound
        // AccessContext → no "lacks Create" loop), then recurse on the fresh
        // terminal state — bounded by MaxRecompileAttempts. Without this, every
        // dynamic NodeType shows a bare "Compilation failed" overlay after every
        // deploy until an operator manually recompiles it.
        //
        // 🚨 Accept Status=Error here too, not just Ok. LatestAssembly{Collection,
        // Path} are ONLY ever written by a SUCCESSFUL compile, so an Error that
        // still carries them is a TRANSIENT recompile failure layered on a prior
        // good build (e.g. the concurrent-self-heal "corrupt cached .dll" load
        // collision) — NOT a genuine source error (which would leave those fields
        // null). A second concurrent enrichment call that subscribes mid-heal can
        // snap that transient Error via BuildSlowPath's settle predicate; treating
        // it as a genuine failure overlaid the instance. Route it into the same
        // requireUsableBuild heal so it waits for the healed Ok instead.
        //
        // Status=Unavailable over a stale recorded build (a replica below its package's dependency
        // floor leaves exactly that, #6195) is deliberately NOT routed here: the self-heal flips only
        // Ok, so nothing would be coming and the activation would sit out the whole settle budget.
        // It takes the "state undetermined" overlay below, whose version-gated self-heal re-binds
        // the instance the moment the OWNER rebuilds it — and the owner's framework-stale kickoff
        // does that on any replica that meets the floor (NodeTypeCompilationHelpers.IsSettledOnAStaleBuild).
        if (def.CompilationStatus is CompilationStatus.Ok or CompilationStatus.Error
            && !string.IsNullOrEmpty(def.LatestAssemblyCollection)
            && !string.IsNullOrEmpty(def.LatestAssemblyPath)
            && compilationService is not null)
        {
            // 🚨 CONFIRM AGAINST STORAGE BEFORE ASKING FOR A REBUILD (2026-09-12). The node in hand
            // came off the mesh hub's MIRROR, and the mirror is exactly the reader that goes stale
            // when the WRITER is another process: during a rolling update two platform generations
            // serve one mesh for the whole termination grace (30 minutes on memex), each with its
            // own framework identity, and the per-NodeType hub's owner grain moves between them.
            // The old generation's compile stamps ITS identity on the record; this generation's
            // mirror replays that snapshot after the old owner drains and its sync stream goes
            // silent (#2409's shape, on the bind path) — while STORAGE already holds the build this
            // generation adopted or compiled. Every activation then took this branch, flipped the
            // type Pending, waited for a "usable" build the other generation could never produce,
            // and timed out onto the "did not settle" overlay: every Store/Plugin instance on memex,
            // for as long as the drain lasted. One authoritative read — the same read
            // ConfirmInFlightAgainstStorage makes one branch up — is what turns a wait into a bind.
            // Attempt 0 only: the retry already re-enters with the node the recompile wait handed
            // back, and asking storage again there would only delay the overlay it has earned.
            var staleGuards = NodeTypeCompilationHelpers.GuardsOf(meshHub);
            if (recompileAttempts == 0 && AuthoritativeTypeRead(meshHub, nodeType) is { } reReadStale)
            {
                return reReadStale()
                    .Take(1)
                    .Timeout(NodeTypeProbeTimeout)
                    .Catch((Exception ex) =>
                    {
                        logger?.LogWarning(ex,
                            "EnrichWithNodeType: could not confirm '{NodeType}' against storage before the "
                            + "framework-stale recompile for '{InstancePath}' — proceeding on the mirror's state",
                            nodeType, node.Path);
                        return Observable.Return<MeshNode?>(null);
                    })
                    .SelectMany(authoritative =>
                    {
                        var chosen = PreferAuthoritative(typeNode, authoritative);
                        if (!ReferenceEquals(chosen, typeNode)
                            && chosen.ContentAs<NodeTypeDefinition>(meshHub.JsonSerializerOptions) is { } fresh
                            && NodeTypeCompilationHelpers.HasUsableBuild(chosen, fresh, staleGuards))
                        {
                            logger?.LogInformation(
                                "EnrichWithNodeType: the mesh-hub mirror reported '{NodeType}' compiled for "
                                + "framework {Compiled} (live {Live}), but storage holds a build for the live "
                                + "framework (version {Version}, {Path}) — binding it for '{InstancePath}' "
                                + "instead of requesting a recompile",
                                nodeType, def.CompiledFrameworkVersion ?? "(null)",
                                NodeTypeCompilationHelpers.FrameworkVersion, chosen.Version,
                                fresh.LatestAssemblyPath, node.Path);
                            return ApplyStreamResult(
                                chosen, node, nodeType, meshConfiguration, compilationService, meshHub,
                                logger, recompileAttempts);
                        }
                        // The authoritative record is judged where it was read; the mirror only
                        // where storage could not answer.
                        var judged = !ReferenceEquals(chosen, typeNode)
                            && chosen.ContentAs<NodeTypeDefinition>(meshHub.JsonSerializerOptions) is { } authoritativeDef
                                ? authoritativeDef
                                : def;
                        return ActOnFrameworkStale(judged);
                    });
            }
            return ActOnFrameworkStale(def);

            // 🚨 ONE decision, three actions, and the decision is pure (DecideFrameworkStale) so its
            // contract is held without a hub: YIELD when this process is LEAVING and another
            // generation stamped the record after it started (#4632's other half), OVERLAY once the recompile budget is
            // spent, RECOMPILE otherwise — the heal every ordinary platform roll relies on.
            IObservable<MeshNode> ActOnFrameworkStale(NodeTypeDefinition judged) =>
                DecideFrameworkStale(
                    judged, NodeTypeCompilationHelpers.FrameworkVersion,
                    meshHub.ServiceProvider.GetService<ProcessBootClock>()?.StartedAtUtc,
                    leaving: meshHub.IsLeaving(), recompileAttempts) switch
                {
                    FrameworkStaleAction.Yield => YieldToNewerGeneration(judged),
                    FrameworkStaleAction.Overlay => OverlayFrameworkStale(),
                    // 🚨 #6195 — a replica below the package's dependency floor never asks for the
                    // shared recompile: nothing compiled anywhere can give IT the dependency it
                    // lacks, and its own hydration would refuse the result. It serves the
                    // below-floor diagnosis instead (RefuseBelowDependencyFloor).
                    _ => UnlessBelowDependencyFloor(
                        meshHub, nodeType,
                        belowFloor => RefuseBelowDependencyFloor(
                            node, nodeType, typeNode, judged, meshHub, logger,
                            $"collection={judged.LatestAssemblyCollection}, path={judged.LatestAssemblyPath}",
                            belowFloor),
                        () => TriggerRecompileAndRetry(
                            node, nodeType, meshConfiguration, compilationService, meshHub,
                            logger, recompileAttempts,
                            reason: $"'{nodeType}' assembly compiled against framework '{def.CompiledFrameworkVersion}' but live framework is '{NodeTypeCompilationHelpers.FrameworkVersion}' — ABI-stale, recompiling",
                            requireUsableBuild: true)),
                };

            // 🚨 A replica on ANOTHER image stamped this record AFTER this process started, and this
            // process is LEAVING (SIGTERM, IsLeaving): the generation that stays owns the type now.
            // Recompiling here would re-key the record back to THIS framework, the newer replica
            // would heal it forward again, and every activation on both would flip Pending in
            // between — the ping-pong that re-keyed 34 records on memex's control instance within
            // minutes of its new replica booting (2026-09-22), each old-generation activation
            // "healing" a build it could never adopt. The record is left exactly as the newer
            // generation wrote it; this instance shows the framework-stale overlay and its
            // version-gated self-heal, which for a draining replica means: until the pod is gone.
            // The census (bake-report's LIVE RECORD CENSUS) reports the same set through the same
            // reader, so what it names since-boot is precisely what this branch refuses to touch.
            IObservable<MeshNode> YieldToNewerGeneration(NodeTypeDefinition owned)
            {
                logger?.LogWarning(
                    "EnrichWithNodeType: {NodeType} was compiled for framework {Compiled} by platform build "
                    + "{Floor} at {StampedAt:O} (this process started {BootedAt:O}, runs {Live} build {LiveBuild}) — "
                    + "a NEWER generation owns the type; NOT recompiling (that would re-key the record "
                    + "backwards). Overlaying '{InstancePath}' as framework-stale instead",
                    nodeType, owned.CompiledFrameworkVersion ?? "(null)", owned.CompiledPlatformVersion ?? "(unknown)",
                    owned.LastCompileSucceededAt,
                    meshHub.ServiceProvider.GetService<ProcessBootClock>()?.StartedAtUtc,
                    NodeTypeCompilationHelpers.FrameworkVersion,
                    NodeTypeCompilationHelpers.LivePlatformVersion ?? "(unknown)", node.Path);
                var (yieldIntro, yieldCta, yieldGuidance) = OverlayCopy(OverlayCause.FrameworkStale);
                return Observable.Return(
                    WithOverlaySelfHeal(
                        WithCompilationErrorOverlay(node, nodeType,
                            "Built against a previous framework version",
                            guidance: yieldGuidance,
                            intro: yieldIntro,
                            callToAction: yieldCta,
                            activityPath: owned.LastCompilationActivityPath),
                        meshHub, nodeType, typeNode.Version, logger));
            }

            IObservable<MeshNode> OverlayFrameworkStale()
            {
                logger?.LogWarning(
                    "EnrichWithNodeType: {NodeType} assembly is compiled against framework {Compiled} but the live framework is {Live}; still ABI-stale after {Attempts} recompile attempt(s) — overlaying recompile prompt",
                    nodeType, def.CompiledFrameworkVersion ?? "(null)",
                    NodeTypeCompilationHelpers.FrameworkVersion, recompileAttempts);
                // Version-gated self-heal: when the operator's recompile lands
                // (a Version-advancing write with a framework-matching build),
                // every instance stuck on this prompt recycles itself.
                var (staleIntro, staleCta, staleGuidance) = OverlayCopy(OverlayCause.FrameworkStale);
                return Observable.Return(
                    WithOverlaySelfHeal(
                        WithCompilationErrorOverlay(node, nodeType,
                            "Built against a previous framework version",
                            guidance: staleGuidance,
                            intro: staleIntro,
                            callToAction: staleCta,
                            activityPath: def.LastCompilationActivityPath),
                        meshHub, nodeType, typeNode.Version, logger));
            }
        }

        // 🚨 The compile state could not be DETERMINED (a settle wait or an assembly
        // lookup timed out and persisted CompilationStatus.Unavailable — see
        // NodeTypeContractHandler). Nothing is known to be wrong with the source, so
        // this page must NOT say "correct the code": it swaps in the same
        // no-code-change-needed copy the slow-path timeout uses, and links the compile
        // log so the operator can see how far the build got.
        //
        // 🚨 Unavailable is ALSO what a below-floor compile stamps (DependencyFloorUnmetException is
        // an availability non-verdict), so the floor is asked FIRST, live, for THIS replica: when it
        // is below the type's package floor the page names the floor refusal — never "timed out …
        // Recompile forces a fresh attempt", which no recompile here can make true. Asked rather
        // than parsed out of CompilationError, because the record is shared and the question is
        // about the replica serving this page.
        if (def.CompilationStatus == CompilationStatus.Unavailable)
        {
            return UnlessBelowDependencyFloor(
                meshHub, nodeType,
                belowFloor => RefuseBelowDependencyFloor(
                    node, nodeType, typeNode, def, meshHub, logger,
                    // An Unavailable record may never have carried a build (a first compile the
                    // floor declined): say so rather than print an empty "collection=, path=".
                    def.LatestAssemblyPath is { Length: > 0 } recordedPath
                        ? $"collection={def.LatestAssemblyCollection}, path={recordedPath}"
                        : "no recorded build",
                    belowFloor),
                () =>
                {
                    var (undeterminedIntro, undeterminedCta, undeterminedGuidance) =
                        OverlayCopy(OverlayCause.StateUndetermined);
                    return Observable.Return(
                        WithOverlaySelfHeal(
                            WithKeyedCompilationErrorOverlay(node, nodeType,
                                def.CompilationError
                                    ?? $"The compile state of NodeType '{nodeType}' could not be determined.",
                                errorText: def.CompilationErrorText,
                                guidance: undeterminedGuidance,
                                intro: undeterminedIntro,
                                callToAction: undeterminedCta,
                                activityPath: def.LastCompilationActivityPath),
                            meshHub, nodeType, typeNode.Version, logger));
                });
        }

        var error = def.CompilationError ?? "Compilation failed";
        // Genuine compile failure — the page wording stays as-is ("correct the
        // code"), but the instance still self-heals: once the author fixes the
        // source and a SUCCESSFUL compile writes back (Version advances +
        // HasUsableBuild turns true), every instance stuck on this overlay
        // recycles itself instead of waiting for a manual Recycle. The compile
        // log link rides along so the broken INSTANCE page reaches the same
        // diagnostics the NodeType's own Overview offers.
        return Observable.Return(
            WithOverlaySelfHeal(
                WithKeyedCompilationErrorOverlay(node, nodeType, error, def.CompilationErrorText,
                    activityPath: def.LastCompilationActivityPath),
                meshHub, nodeType, typeNode.Version, logger));
    }

    /// <summary>
    /// Self-heal entrypoint for "persisted Status=Ok but assembly is missing":
    /// flips <see cref="NodeTypeDefinition.CompilationStatus"/> to
    /// <see cref="CompilationStatus.Pending"/> on the per-NodeType MeshNode,
    /// waits for the watcher to drive the recompile back to a terminal state
    /// (Ok with valid fields, or Error), then recurses
    /// <see cref="ApplyStreamResult"/> on the new state with
    /// <paramref name="recompileAttempts"/> incremented so the retry is
    /// bounded by <see cref="MaxRecompileAttempts"/>.
    ///
    /// <para>The Pending flip is conditional: only writes when the current
    /// Status is still Ok. If the per-NodeType hub has already been kicked
    /// (Pending / Compiling) by another caller, we just wait for the
    /// terminal state — no duplicate kick, no race against the watcher's
    /// Pending → Compiling transition.</para>
    /// </summary>
    private static IObservable<MeshNode> TriggerRecompileAndRetry(
        MeshNode node,
        string nodeType,
        MeshConfiguration meshConfiguration,
        IMeshNodeCompilationService? compilationService,
        IMessageHub meshHub,
        ILogger? logger,
        int recompileAttempts,
        string reason,
        long? staleVersion = null,
        bool requireUsableBuild = false)
    {
        logger?.LogInformation(
            "EnrichWithNodeType: self-heal recompile #{Attempt} for {NodeType} — {Reason}",
            recompileAttempts + 1, nodeType, reason);

        var enrichAccessService = meshHub.ServiceProvider.GetService<AccessService>();
        var typeStream = meshHub.GetWorkspace().GetMeshNodeStream(nodeType);
        // 🚨 The Ok→Pending flip is a framework-internal self-heal — it MUST run under SYSTEM
        // identity, exactly like the sibling stale-Ok heal above and the compile watcher's compile
        // dispatch. This cold cross-hub Update's side effect runs on the stream-emission thread,
        // where the inbound AccessContext (the user who activated the instance) has been wiped by
        // the reactive hops of the enrichment chain. Without the System scope the resulting
        // PatchDataRequest posts a NULL AccessContext, fails closed at the sender, and the Pending
        // flip never reaches the NodeType hub → the compile watcher never fires → the
        // HasUsableBuild wait below never settles → the per-instance hub's HubReady never fires →
        // Orleans deactivates it on the 30s callback timeout. That is the FrameworkStaleAssembly
        // CI flake (it "passes locally" only because the inbound context survived more often there).
        // 🚨 RunAsSystem, never `Observable.Using(AccessContextScope.AsSystem, …)` (#1444/#1790):
        // that shape leaves System ambient for the subscriber (Rx forwards OnNext before Using
        // disposes) and restores on whichever thread the inner observable terminates. This method
        // RETURNS its observable, so the leak would be inherited by everything the caller composes
        // on the emission — the widest possible version of the bug. RunAsSystem seals both ends
        // inside the one Subscribe; the cold Update inside is unchanged.
        return enrichAccessService.RunAsSystem(
                // 🚨 ContentAs, never `curr.Content is NodeTypeDefinition`. This lambda runs against
                // the CROSS-HUB mirror value, which UpdateRemote passes through un-materialized: on a
                // JsonElement snapshot the CLR type test fails, the lambda returns `curr` unchanged,
                // and the whole self-heal recompile is a SILENT no-op (the framework even logs
                // `[UpdateRemote] NO-OP … contentType=JsonElement` for exactly this shape). The
                // sibling stale-Ok heal in BuildSlowPath already reads it correctly; these two were
                // missed, so the one mechanism meant to un-stick a stranded type could not fire.
                () => typeStream.Update(curr =>
                {
                    if (curr.ContentAs<NodeTypeDefinition>(meshHub.JsonSerializerOptions, logger)
                            is { CompilationStatus: CompilationStatus.Ok } cdef)
                        return curr with
                        {
                            // THE Pending door (#3390) — same reason as the sibling stale-Ok heal.
                            Content = NodeTypeCompilationHelpers.DispatchPending(cdef, meshHub)
                        };
                    return curr;
                }))
            .Take(1)
            // Same fresh-pod fix as BuildSlowPath: after the Ok→Pending flip above the
            // recompile is in flight, so wait for it to FINISH — never fault-and-cache
            // if the (possibly queue-delayed) compile outlasts the wall-clock. The
            // wall-clock only bounds the case where no compile ever goes in flight.
            .SelectMany(flipped =>
            {
                // 🚨 Arm the stale-re-snap version gate ONLY when a recompile is genuinely
                // coming. The gate says "the state I already rejected is not an answer — keep
                // waiting", which is right only if something is going to produce a NEW state.
                //
                // The flip lambda above is conditional (it only moves a terminal Ok), and the
                // Update hands back the resulting node, so that node tells us which world we
                // are in:
                //  • Pending — either we just flipped it, or another caller already kicked it.
                //    Either way a compile is in flight and will write a version-advancing
                //    terminal state. Gate ON.
                //  • anything else (e.g. a Status=Error that still carries assembly
                //    coordinates, which HasUsableBuild deliberately accepts) — the flip was a
                //    no-op, no compile is coming, and gating would only burn the whole
                //    no-progress budget before reaching the same conclusion. Gate OFF, so the
                //    terminal state we already have settles immediately, exactly as before.
                // ContentAs, for the same reason as the flip lambda above: read by CLR type test
                // this gate silently answered "no compile is coming" for every un-materialized
                // snapshot, which is the normal shape on the mirror.
                var gate = flipped?.ContentAs<NodeTypeDefinition>(meshHub.JsonSerializerOptions, logger)
                        is { CompilationStatus: CompilationStatus.Pending }
                    ? staleVersion
                    : null;
                return WaitForCompileSettled(typeStream, typeStream
                .Where(typeNode => IsRecompileSettled(
                    typeNode, gate, requireUsableBuild, meshHub.JsonSerializerOptions,
                    NodeTypeCompilationHelpers.GuardsOf(meshHub)))
                .Take(1),
                SlowPathTimeout,
                () => new TimeoutException(
                    $"NodeType '{nodeType}' recompile did not settle and no compile is " +
                    $"in flight (within {SlowPathTimeout.TotalSeconds:0}s)."),
                scheduler: null, options: meshHub.JsonSerializerOptions,
                inFlightGrace: InFlightOverlayGrace,
                // 🚨 THE memex 2026-08-10 PATH. A parked source error that still carries the
                // assembly coordinates of an EARLIER good build routes here (ApplyStreamResult
                // reads it as "ABI-stale, recompile"), and IsRecompileSettled then accepts only a
                // genuinely usable build — which a parked type can never produce. Without the
                // probe this wait is a guaranteed 60 s, longer than the 30 s any writer allows.
                parkedFault: ParkedFaultProbe(meshHub, nodeType))
                // Grace path (still Pending/Compiling — the framework-bump sweep queues
                // every dynamic type): stop holding the activation and serve the live
                // progress overlay; its self-heal recycles the instance when the build lands.
                .SelectMany(newTypeNode => IsCompileInFlight(newTypeNode, meshHub.JsonSerializerOptions)
                    ? WithCompilationInProgressOverlay(node, nodeType, newTypeNode, meshHub, logger)
                    : ApplyStreamResult(
                        newTypeNode, node, nodeType, meshConfiguration,
                        compilationService, meshHub, logger, recompileAttempts + 1));
            });
    }

    /// <summary>
    /// Terminal-state predicate for the self-heal recompile started by
    /// <see cref="TriggerRecompileAndRetry"/>: decides whether an emission on the NodeType's
    /// stream is a genuine ANSWER to the recompile we just kicked off, or must be waited past.
    /// Split out so the contract is unit-testable without a mesh (<c>RecompileSettlePredicateTest</c>),
    /// exactly as <see cref="ArmOverlaySelfHeal"/> is.
    ///
    /// <para>🚨 The hazard this exists for: the Ok→Pending flip that starts the recompile is a
    /// cross-hub JSON-merge patch and does NOT round-trip synchronously, so for a few ms the
    /// stream still replays the PRE-FLIP node — the very state we already rejected. Accepting it
    /// "settles" the wait in ~0 ms, burns the single <see cref="MaxRecompileAttempts"/> retry
    /// before the recompile has even started, and drops the instance onto the error overlay or
    /// the silent default-config fallback. Worse, that fallback arms a
    /// <see cref="WithOverlaySelfHeal"/> watcher gated at the SAME version, so when the
    /// recompile we started lands a newer usable build the watcher immediately recycles the
    /// freshly-created instance hub — destroying the request that triggered the activation
    /// (the ThreadAgentIntegrationTest 60 s stall).</para>
    ///
    /// <para>The rules, in order:</para>
    /// <list type="bullet">
    ///   <item>Content that is not a <see cref="NodeTypeDefinition"/> — nothing left to wait on.</item>
    ///   <item>An IN-FLIGHT compile (Pending / Compiling) is never a terminal.</item>
    ///   <item><paramref name="requireUsableBuild"/> (the framework-stale heal): the ONLY
    ///     acceptable terminal is a genuinely usable build — checked BEFORE the Error
    ///     short-circuit, so a transient collision Error from a concurrent self-heal is ridden
    ///     through rather than frozen onto the instance.</item>
    ///   <item>Otherwise, when <paramref name="staleVersion"/> is set (the bytes-missing heals),
    ///     an emission whose Version has not ADVANCED past it is the stale re-snap — not news.</item>
    ///   <item>Then: a real Error is terminal, and so is an Ok carrying assembly coordinates.</item>
    /// </list>
    /// Bounded either way: <see cref="WaitForCompileSettled"/> disarms its wall clock only once a
    /// compile is genuinely in flight, and a compile always writes a version-advancing terminal
    /// state; if no compile starts, the no-progress deadline surfaces the overlay.
    /// </summary>
    internal static bool IsRecompileSettled(
        MeshNode typeNode, long? staleVersion, bool requireUsableBuild,
        System.Text.Json.JsonSerializerOptions? options = null,
        NodeTypeCompilationHelpers.BuildGuards? guards = null)
    {
        // Read the definition through ContentAs — the same accessor ApplyStreamResult uses on
        // whatever this admits. A CLR type test is blind to an un-materialized (JsonElement /
        // JsonNode) mirror snapshot and would answer "settled" for EVERY one of them; see
        // IsCompileSettled's remarks for the full mechanism.
        var d = typeNode.ContentAs<NodeTypeDefinition>(
            options ?? System.Text.Json.JsonSerializerOptions.Default);
        if (d is null)
            return true; // not a NodeTypeDefinition — nothing left to wait on

        // An in-flight compile is transitional. Settling here would freeze the instance's
        // HubConfiguration onto a mid-recompile state for the hub's whole lifetime (enrichment
        // binds ONCE and never re-observes) — the rbuergi/CatBond/AtlanticBond symptom.
        if (d.CompilationStatus is CompilationStatus.Pending or CompilationStatus.Compiling)
            return false;

        // 🚨 Framework-stale heal: the ONLY acceptable terminal is a GENUINELY USABLE build (the
        // framework version now matches), and this MUST be checked BEFORE the Error short-circuit
        // below. While a stale-Ok type is rebuilt, a CONCURRENT self-heal recompile (the instance
        // is enriched twice — routing AND activation — so two Ok→Pending flips race) can collide
        // and transiently flip the NodeType to Error ("Failed to load assembly … corrupt cached
        // .dll") for a few ms before the next compile lands the healed Ok. Settling on that
        // transient Error (the old `if Error return true` ordering) froze the INSTANCE on the
        // compilation-error overlay for its whole lifetime even though the NodeType reaches Ok
        // ~80 ms later. The source is known-good (it produced the stale-but-valid assembly), so
        // ride through to HasUsableBuild rather than giving up. Pinned by
        // FrameworkStaleInstanceRenderTest. If the rebuild genuinely never lands,
        // WaitForCompileSettled's no-progress deadline surfaces the overlay — never a longer hang.
        // The modules-hash join (#1664 step 11) matters HERE specifically: on a module-only
        // update the pre-flip stale build still passes the framework-only check, so without the
        // hash this predicate would settle in ~0 ms on the very state the heal rejected — the
        // exact burn-the-retry hazard the remarks above describe, in modules-stale clothing.
        if (requireUsableBuild)
            return NodeTypeCompilationHelpers.HasUsableBuild(typeNode, d, guards);

        // The stale pre-flip re-snap (see the remarks above): not news, keep waiting.
        if (staleVersion is { } stale && typeNode.Version <= stale)
            return false;

        // Error is terminal — and so is Unavailable: a driver has already given up
        // determining the state, so no further emission is coming and waiting out the
        // no-progress budget would only delay the overlay.
        if (d.CompilationStatus is CompilationStatus.Error or CompilationStatus.Unavailable)
            return true;

        return (typeNode.HubConfiguration != null
                && !string.IsNullOrEmpty(d.LatestAssemblyPath))
            || (d.CompilationStatus == CompilationStatus.Ok
                && !string.IsNullOrEmpty(d.LatestAssemblyCollection)
                && !string.IsNullOrEmpty(d.LatestAssemblyPath));
    }

    /// <summary>
    /// Dispatches an <see cref="IAssemblyStore"/> lookup. Sentinel collection
    /// <c>"framework"</c> routes to <see cref="FrameworkAssemblyStore"/>; any
    /// other value routes to the registered <see cref="IAssemblyStore"/>
    /// (blob / filesystem). Null/empty collection short-circuits to a null
    /// emission so callers can fall through to the error overlay.
    /// </summary>
    /// <summary>
    /// Whether an activation that resolved bytes with <paramref name="boundMvid"/> for a type
    /// publishing <paramref name="publishedMvid"/> must REFUSE the bind and recompile instead —
    /// true exactly when the identities give EVIDENCE of a mismatch
    /// (<see cref="ServedBuildIdentity.Mismatch"/>: both present and different; a legacy node
    /// without a published MVID never refuses) and the bounded retry budget
    /// (<see cref="MaxRecompileAttempts"/>) is not exhausted. Pure — pinned by
    /// <c>ServedBuildIsVerifiableTest</c>.
    /// </summary>
    internal static bool ShouldRefuseStaleBind(
        string? publishedMvid, string? boundMvid, string nodeType, int recompileAttempts)
        => recompileAttempts < MaxRecompileAttempts
           && ServedBuildIdentity.Mismatch(publishedMvid, boundMvid, nodeType) is not null;

    /// <summary>
    /// Why the configuration extraction over a RECORDED build gave this process nothing it can
    /// bind — or null when the build loaded. The discriminator is
    /// <see cref="NodeCompilationResult.AssemblyLocation"/>: <c>CompileResultFromAssembly</c>
    /// records a location ONLY when the assembly loaded and its provider attributes were read, and
    /// returns a null location (with the loader's reason appended to the log as an Error) on every
    /// failure branch — the file absent, deleted as older than the framework, a
    /// <see cref="BadImageFormatException"/>, a context closed to loads, or types that could not be
    /// realised.
    ///
    /// <para>🚨 A loaded build with NO configuration is not a failure and returns null: a NodeType
    /// may legitimately declare no <c>configuration</c> expression, and the default chain is then
    /// the right binding. Only "the recorded bytes did not load here" is refused.</para>
    ///
    /// <para>Pure — pinned by <c>AnUnloadableBuildIsNeverASilentDefaultTest</c> (#4471).</para>
    /// </summary>
    internal static string? UnloadableBuildDetail(NodeCompilationResult? extraction)
    {
        if (extraction is null)
            return "the configuration extraction produced no result";
        if (!string.IsNullOrEmpty(extraction.AssemblyLocation))
            return null;
        return extraction.Log?.Messages
                   .LastOrDefault(m => m.LogLevel >= LogLevel.Error)?.Message
               ?? "the recorded build did not load in this process";
    }

    /// <summary>
    /// 🚨 <b>#4471 — a recorded build that does not LOAD in this process is refused, never bound as
    /// the silent default configuration.</b> The two extraction sites (the hot path and the pinned
    /// release) used to hand an empty extraction straight to <c>ApplyEntry</c> with
    /// <c>hubConfig: null</c>: the instance activated on the mesh default chain alone — none of
    /// its type's handlers, layout areas or <c>WithInitialization</c> watchers — and, because a hub
    /// resolves its configuration exactly once and the stale-assembly watcher fires only when the
    /// PUBLISHED build changes, it stayed that way for the grain's whole life. Nothing logged it at
    /// the bind.
    ///
    /// <para><b>Measured on memex.systemorph.com, 2026-09-16.</b> At 00:49:15Z, ~2 minutes after a
    /// pod started, <c>Failed to load assembly for Hosting/PlatformBuildInbox</c> was logged for six
    /// NodeTypes within four seconds. <c>Hosting/PlatformBuilds</c> — the single instance the Hosting
    /// module's <c>InboxHubAnchor</c> holds activated for the life of the process — then served reads
    /// for twenty hours while none of its type's initialisers ran: 125+ webhook deliveries sat
    /// unconsumed, the fleet watch wrote nothing, and the build queue, triage intake and self-update
    /// routing were dead with it. The NodeType's own record read <c>Ok</c> throughout. A restart
    /// (21:17Z) re-activated the hub on a loadable build and it drained 303 deliveries at once.
    /// Instances that were re-activated later healed on their own; the anchored one never
    /// re-activated, which is why it was the one that stayed dark.</para>
    ///
    /// <para><b>What it does instead</b> is exactly what the bytes-MISSING sibling
    /// (#3934 clause 4) and the stale-bind refusal (#2471) already do, because the state is the
    /// same one — a build is recorded and this process cannot use it: within the retry budget,
    /// <see cref="TriggerRecompileAndRetry"/> mints fresh bytes and re-enriches against them; once
    /// the budget is spent, the assembly-unavailable DIAGNOSIS overlay (which names the loader's
    /// reason, Nacks typed requests instead of ignoring them, and self-heals on the next NodeType
    /// write).</para>
    /// </summary>
    /// <summary>
    /// What a faulted configuration extraction means for the bind: a refusal by THIS replica's
    /// dependency floor (#6195) kept as itself, every other fault as the loader's verdict text.
    /// Pure.
    /// </summary>
    /// <param name="ex">The extraction's fault.</param>
    internal static (NodeCompilationResult? Result, string? Fault, DependencyFloorUnmetException? BelowFloor)
        ExtractionFault(Exception ex) =>
        ex is DependencyFloorUnmetException belowFloor
            ? (null, null, belowFloor)
            : (null, $"{ex.GetType().Name}: {ex.Message}", null);

    /// <summary>
    /// 🚨 <b>#6195 — a build THIS replica refused to load because it does not meet the dependency
    /// floor of the type's package is diagnosed locally, never "healed" by a shared recompile.</b>
    ///
    /// <para>Routed through <see cref="RefuseUnloadableBind"/>, the refusal reached
    /// <see cref="TriggerRecompileAndRetry"/>, which flips the type's ONE shared record from
    /// <c>Ok</c> to <c>Pending</c>. During a mixed-generation roll every cold instance activation on
    /// a below-floor replica did that, so a healthy type was rebuilt over and over on whichever
    /// replica owned it — and no rebuild can help: what is missing is a dependency of the
    /// ACTIVATING replica, which a compile anywhere cannot change. So the instance serves the
    /// no-code-change-needed diagnosis naming the unmet requirement, the record is left exactly as
    /// it is, and the overlay's version-gated self-heal re-enriches once the type is written again
    /// (a replica that meets the floor, or this one after its modules move).</para>
    /// </summary>
    private static IObservable<MeshNode> RefuseBelowDependencyFloor(
        MeshNode node,
        string nodeType,
        MeshNode typeNode,
        NodeTypeDefinition def,
        IMessageHub meshHub,
        ILogger? logger,
        string bytes,
        DependencyFloorUnmetException belowFloor)
    {
        logger?.LogWarning(
            "EnrichWithNodeType: the recorded build of {NodeType} ({Bytes}) is NOT loaded on this replica "
            + "for instance '{InstancePath}' — {Unmet}. No recompile is requested: the record stays as it "
            + "is, and the replicas that meet the floor keep serving the build (#6195).",
            nodeType, bytes, node.Path, belowFloor.Unmet);
        return Observable.Return(
            WithOverlaySelfHeal(
                WithBelowPackageFloorOverlay(node, nodeType, bytes, belowFloor.Unmet,
                    def.LastCompilationActivityPath),
                meshHub, nodeType, typeNode.Version, logger));
    }

    /// <summary>
    /// The BELOW-PACKAGE-FLOOR overlay (<see cref="RefuseBelowDependencyFloor"/>): the type's
    /// package declares a floor — <c>minMeshVersion</c>, or a <c>requires</c> range on another
    /// package — that THIS instance does not meet, so its build is neither compiled nor loaded here.
    ///
    /// <para>🚨 <b>Its own page, never the timeout page.</b> This refusal used to borrow
    /// <see cref="OverlayCause.StateUndetermined"/>'s copy, so a reader was told the type "did not
    /// report its compilation state in time", that the last attempt "timed out", and that
    /// <b>Recompile</b> "forces a fresh attempt" — directly under the sentence that names the floor
    /// (measured on a 3.x memex instance: <c>package 'Marketing' requires platform ≥ 4.0.13190; this
    /// instance runs 3.1.13482</c>). Nothing timed out, and no compile on this instance can meet a
    /// floor: the instance has to move (a newer platform), or the package has to (its sources
    /// synced from the branch of the instance's own platform line). The page says exactly that.</para>
    ///
    /// <para>A sibling of <see cref="WithClosedTypeSetOverlay"/> for the same reason: the copy is
    /// resolved through <c>host.Localize</c> at RENDER time, off the viewer's locale. The NACK is
    /// the one <see cref="WithKeyedCompilationErrorOverlay"/> sent for this refusal before — callers
    /// that classify it keep seeing the same signal; only the page changed.</para>
    /// </summary>
    internal static MeshNode WithBelowPackageFloorOverlay(
        MeshNode node, string nodeType, string bytes, string unmet, string? activityPath)
    {
        Func<MessageHubConfiguration, MessageHubConfiguration> overlay =
            config => config.AddLayout(layout =>
                layout.WithNodePage(MeshNodeLayoutAreas.OverviewArea, (host, _) =>
                    Observable.Return<UiControl?>(Controls.Stack
                        .WithStyle(CompilationErrorCardStyle)
                        .WithView(Controls.Markdown(BuildBelowPackageFloorMarkdown(
                            (key, args) => host.Localize(key, args),
                            nodeType, bytes, unmet, activityPath)))),
                    EmergencyPageProvenance));
        var nack = new UnhandledMessageNack(
            $"NodeType '{nodeType}' has no usable hub configuration for '{node.Path}': "
            + $"'{nodeType}' ({bytes}): {unmet}",
            ErrorType.CompilationFailed,
            nodeType);
        // 🚨 MeshWeaver#8765: the activation must not STAY on a replica below the floor. A replica that
        // meets it serves the type; this one can only show the card. Marked, the hosting grain hands the
        // address to a silo of a newer build as soon as one is Active — before, it sat here until this pod
        // drained (the fleet-watch sweep stood still ~12 min on 2026-12-08 06:32–06:44Z while two
        // replacement pods were Active), and every self-heal recycle re-placed it on the same replica.
        return node with { HubConfiguration = config => overlay(config).Set(nack).LeaveWhenBelowFloor() };
    }

    /// <summary>Localization key for the below-package-floor overlay's lead-in.</summary>
    internal const string BelowPackageFloorIntroKey = "ui.belowPackageFloorIntro";

    /// <summary>Localization key for the below-package-floor overlay's guidance paragraph.</summary>
    internal const string BelowPackageFloorGuidanceKey = "ui.belowPackageFloorGuidance";

    /// <summary>
    /// The below-package-floor page's markdown (<see cref="WithBelowPackageFloorOverlay"/>). The
    /// refusal sentence itself (<paramref name="unmet"/>) is the floor reader's verbatim statement
    /// of the facts — package, floor, what this instance runs — and is shown as such.
    /// </summary>
    internal static string BuildBelowPackageFloorMarkdown(
        Func<string, object?[], string> localize,
        string nodeType,
        string bytes,
        string unmet,
        string? activityPath)
        => BuildCompilationErrorMarkdownText(
            errorMessage: $"'{nodeType}' ({bytes}): {unmet}",
            guidance: localize(BelowPackageFloorGuidanceKey, []),
            intro: localize(BelowPackageFloorIntroKey, []),
            callToAction: localize(NoCodeChangeNeededKey, []),
            activityPath: activityPath,
            activityLinkLabel: localize("ui.viewCompileLog", []),
            heading: localize(PageUnavailableHeadingKey, []));

    /// <summary>
    /// Runs <paramref name="proceed"/> unless THIS process is below the declared dependency floor of
    /// <paramref name="nodeType"/>'s package (<see cref="INodeTypeDependencyFloor"/>, #6195), in which
    /// case <paramref name="refuse"/> answers instead. No floor registered, or nothing judged, runs
    /// <paramref name="proceed"/> exactly as before.
    /// </summary>
    private static IObservable<MeshNode> UnlessBelowDependencyFloor(
        IMessageHub meshHub,
        string nodeType,
        Func<DependencyFloorUnmetException, IObservable<MeshNode>> refuse,
        Func<IObservable<MeshNode>> proceed)
    {
        if (meshHub.ServiceProvider.GetService<INodeTypeDependencyFloor>() is not { } floor)
            return proceed();
        return floor.Unmet(nodeType)
            .Take(1)
            .DefaultIfEmpty(null)
            .SelectMany(unmet => unmet is null
                ? proceed()
                : refuse(new DependencyFloorUnmetException(nodeType, unmet)));
    }

    private static IObservable<MeshNode> RefuseUnloadableBind(
        MeshNode node,
        string nodeType,
        MeshNode typeNode,
        NodeTypeDefinition def,
        MeshConfiguration meshConfiguration,
        IMeshNodeCompilationService compilationService,
        IMessageHub meshHub,
        ILogger? logger,
        int recompileAttempts,
        string bytes,
        string detail)
    {
        if (recompileAttempts >= MaxRecompileAttempts)
        {
            logger?.LogWarning(
                "EnrichWithNodeType: the recorded build of {NodeType} ({Bytes}) still does not load in "
                + "this process after {Attempts} recompile attempt(s) — instance '{InstancePath}' serves "
                + "the assembly-unavailable diagnosis, NOT the default configuration: {Detail}",
                nodeType, bytes, recompileAttempts, node.Path, detail);
            // The explanation is the shared AssemblyUnavailable copy (intro/guidance). The error
            // slot carries only identifiers and the loader's VERBATIM reason — upstream text, like
            // a Roslyn diagnostic — so this branch adds no platform prose baked in one language
            // at enrichment time.
            var (intro, callToAction, guidance) = OverlayCopy(OverlayCause.AssemblyUnavailable);
            return Observable.Return(
                WithOverlaySelfHeal(
                    WithCompilationErrorOverlay(node, nodeType,
                        $"'{nodeType}' ({bytes}): {detail}",
                        guidance: guidance,
                        intro: intro,
                        callToAction: callToAction,
                        activityPath: def.LastCompilationActivityPath),
                    meshHub, nodeType, typeNode.Version, logger));
        }
        return TriggerRecompileAndRetry(
            node, nodeType, meshConfiguration, compilationService, meshHub,
            logger, recompileAttempts,
            reason: $"the recorded build of '{nodeType}' ({bytes}) did not load in this process "
                + $"({detail}) — refusing the silent default bind (#4471)",
            staleVersion: typeNode.Version);
    }

    private static IObservable<string?> ResolveAssembly(
        IMessageHub meshHub, string? collection, string nodeTypePath, long version,
        string? contentPath = null, string? assemblyMvid = null, ILogger? logger = null)
    {
        if (string.IsNullOrEmpty(collection)) return Observable.Return<string?>(null);
        // The framework's own assemblies are in-process by construction — nothing to re-fetch.
        if (string.Equals(collection, FrameworkAssemblyStore.CollectionName, StringComparison.Ordinal))
            return ((IAssemblyStore)FrameworkAssemblyStore.Instance).TryGetBuildPath(nodeTypePath, version, contentPath, assemblyMvid);
        var store = meshHub.ServiceProvider.GetService<IAssemblyStore>() ?? NullAssemblyStore.Instance;
        // 🚨 By IDENTITY, not by key: the record names the content path and MVID it published,
        // and several builds can share one version key (see IAssemblyStore.TryGetBuildPath).
        // 🚨 #6052 ask 2 — a miss here is the bytes-missing state of a SHARED record over a store
        // this pod may not share. Before any recompile is routed to the owner (which lands the
        // bytes on the owner's pod again), the shipped build is re-fetched from the registry and
        // landed under the record's own key — only when it IS the build the record names
        // (ShippedBuildRefetch). A null still falls through to the recovery below, unchanged.
        return ShippedBuildRefetch.ResolveOrRefetch(
            meshHub.ServiceProvider, store,
            new MissingBuild(nodeTypePath, version, contentPath, assemblyMvid), logger);
    }

    /// <summary>
    /// Parses the leading <c>yyyyMMddHHmmss</c> timestamp from a Release version
    /// (<c>{yyyyMMddHHmmss}-{8hash}</c>) into a long usable as the store version
    /// key. Returns 0 when the version string does not match the expected shape —
    /// the store's <c>TryGetAssemblyPath</c> will then miss and the caller falls
    /// through to the error overlay.
    /// </summary>
    private static long TryParseReleaseVersion(string? version)
    {
        if (string.IsNullOrEmpty(version)) return 0;
        var dash = version.IndexOf('-');
        var head = dash > 0 ? version[..dash] : version;
        return long.TryParse(head, out var v) ? v : 0;
    }

    /// <summary>
    /// Static-fast-path overload that does not touch <c>AssemblyLocation</c> at all —
    /// the framework assembly is already loaded by virtue of the static provider
    /// being in-process. Use this for static / framework NodeTypes.
    /// </summary>
    private static MeshNode ApplyEntry(
        MeshNode node,
        Func<MessageHubConfiguration, MessageHubConfiguration>? hubConfig,
        string nodeType,
        MeshConfiguration meshConfiguration)
        => ApplyEntry(node, localAssemblyPath: null, hubConfig, nodeType, meshConfiguration);

    /// <summary>
    /// Dynamic-path overload. The store-resolved <paramref name="localAssemblyPath"/>
    /// is no longer stamped onto the produced instance MeshNode — the assembly
    /// has already been loaded into a per-release ALC by
    /// <c>compilationService.GetConfigurationsFromExistingAssembly</c> (which
    /// the caller invoked to recover <paramref name="hubConfig"/>), so the
    /// HubConfiguration delegate closure resolves against the right ALC by
    /// construction. The localAssemblyPath argument is retained for symmetry
    /// with the producing call sites; it's effectively unused here.
    /// </summary>
    private static MeshNode ApplyEntry(
        MeshNode node,
        string? localAssemblyPath,
        Func<MessageHubConfiguration, MessageHubConfiguration>? hubConfig,
        string nodeType,
        MeshConfiguration meshConfiguration)
    {
        _ = localAssemblyPath;
        _ = nodeType;
        _ = meshConfiguration;
        return node with { HubConfiguration = node.HubConfiguration ?? hubConfig };
    }

    /// <summary>
    /// Self-healing wrap for a STUCK per-instance binding — the fix for the
    /// memex 2026-07-25/26 incident: an instance enriched while its NodeType
    /// was unsettled (pod restart wiped pod-local assemblies, recompile
    /// storm-delayed, per-NodeType hub unreachable) binds the compilation-error
    /// overlay — or the silent default-config fallback — ONCE, and the
    /// <see cref="EnrichWithNodeType"/> re-enrichment short-circuit keeps that
    /// binding for the grain's whole lifetime, even after the type compiles
    /// green seconds later. Operators had to post manual DisposeRequests per
    /// instance (the Underwriting root sat on "This page can't be displayed"
    /// for ~14h).
    ///
    /// <para>The wrap adds a <c>WithInitialization</c> to the enriched node's
    /// HubConfiguration that arms a BACKGROUND watcher on the instance hub:
    /// it observes the NodeType's MeshNode stream — the SAME
    /// <c>meshHub.GetWorkspace().GetMeshNodeStream(nodeType)</c> source the
    /// slow path reads — and on the first GENUINELY USABLE state
    /// (<c>NodeTypeCompilationHelpers.HasUsableBuild</c>) past
    /// <paramref name="typeVersionAtOverlay"/> posts a <see cref="DisposeRequest"/>
    /// to the instance's OWN address — the exact recycle idiom of
    /// <see cref="RecycleLayoutArea"/>. The hub tears down, the grain
    /// deactivates, and the NEXT access re-enriches from scratch against the
    /// now-usable NodeType. The watcher never blocks initialization and is
    /// disposed with the hub (<c>RegisterForDisposal</c>).</para>
    ///
    /// <para>🚨 <paramref name="typeVersionAtOverlay"/> is the anti-loop gate.
    /// At the call sites that hold a type node (pinned-release, ABI-stale,
    /// genuine Error, bytes-missing default fallback) the CURRENT replayed
    /// state can ALREADY satisfy HasUsableBuild — e.g. a pinned release is
    /// missing while the latest build is fine, or the bytes are absent only on
    /// THIS pod — so an ungated watcher would fire on the replay and
    /// recycle → re-overlay → recycle in a hot loop. Requiring the type's
    /// Version to ADVANCE bounds it to at most one self-recycle per NodeType
    /// write. Pass null ONLY where no type node was in hand (slow-path
    /// timeout / probe-missing): a currently-usable state would have settled
    /// instead of timing out, so the first usable emission is genuine news
    /// there.</para>
    ///
    /// <para>Works on a null HubConfiguration too (the silent default-config
    /// fallback): the wrap then starts from the bare configuration and
    /// <c>MeshNodeHubFactory</c> still composes
    /// <c>DefaultNodeHubConfiguration</c> underneath, so the instance keeps
    /// serving the generic areas until it heals.</para>
    ///
    /// <para>🚨 <b>The watcher must not be fed ONLY by the stream the fault came from</b>
    /// (issue #1814 defect B). Both original heal routes read
    /// <c>meshHub.GetWorkspace().GetMeshNodeStream(nodeType)</c> — the same stream whose
    /// silence made the slow path time out — so when that stream stops emitting, the fault card is
    /// permanent: on memex, 2026-08-17, twelve plugin roots served it for 1 h 24 m after
    /// <c>Store/Plugin</c> had compiled successfully on both pods, with no overlay or "did not
    /// settle" event logged in the preceding 30–40 minutes and no operator remedy short of
    /// recycling each root by hand. So the wrap also hands the watcher an INDEPENDENT
    /// <see cref="AuthoritativeTypeRead"/> and the mesh's <see cref="OverlayHealBudget"/>: the card
    /// is re-evaluated on a widening ladder against storage, and the recycle it triggers is spaced
    /// across hub lifetimes so a non-converging pair cannot spin.</para>
    /// </summary>
    internal static MeshNode WithOverlaySelfHeal(
        MeshNode overlaid,
        IMessageHub meshHub,
        string nodeType,
        long? typeVersionAtOverlay,
        ILogger? logger)
    {
        var baseConfig = overlaid.HubConfiguration;
        Func<MessageHubConfiguration, MessageHubConfiguration> withWatcher = config =>
            (baseConfig is null ? config : baseConfig(config))
                .WithInitialization(instanceHub =>
                {
                    // Fire-and-forget: a watcher that cannot be armed must never
                    // fault hub initialization — worst case is the pre-fix world
                    // ("manual Recycle heals it"), never a dead instance hub.
                    try
                    {
                        instanceHub.RegisterForDisposal(ArmOverlaySelfHeal(
                            meshHub.GetWorkspace().GetMeshNodeStream(nodeType),
                            instanceHub.Address.ToString(),
                            instanceHub.JsonSerializerOptions,
                            recycle: OverlaySelfHealRecycle(instanceHub, nodeType, logger),
                            reportStuck: () => ReportStuckOverlayToAdmins(instanceHub, nodeType, logger),
                            nodeType, typeVersionAtOverlay, logger,
                            guards: NodeTypeCompilationHelpers.GuardsOf(meshHub),
                            // The escape hatch out of a permanently silent type stream — see
                            // ArmOverlaySelfHeal's re-evaluation route (issue #1814 defect B).
                            reRead: AuthoritativeTypeRead(meshHub, nodeType),
                            budget: meshHub.ServiceProvider.GetService<OverlayHealBudget>(),
                            buildLoadable: (t, d) => BuildBytesPresent(meshHub, t, d)));
                    }
                    catch (Exception ex)
                    {
                        logger?.LogWarning(ex,
                            "Overlay self-heal: could not arm the NodeType watcher for '{NodeType}' on instance '{InstancePath}'",
                            nodeType, instanceHub.Address);
                    }
                });
        return overlaid with { HubConfiguration = withWatcher };
    }

    /// <summary>
    /// Whether the assembly store of THIS process holds the bytes of the build a NodeType record
    /// names (by identity, never refetching) — the "loadable" half of "usable" for an in-flight
    /// type (see <see cref="ArmOverlaySelfHeal"/>). The framework's own assemblies are in-process.
    /// </summary>
    private static IObservable<bool> BuildBytesPresent(
        IMessageHub meshHub, MeshNode typeNode, NodeTypeDefinition def)
    {
        if (string.Equals(def.LatestAssemblyCollection, FrameworkAssemblyStore.CollectionName, StringComparison.Ordinal))
            return Observable.Return(true);
        var store = meshHub.ServiceProvider.GetService<IAssemblyStore>() ?? NullAssemblyStore.Instance;
        return store
            .TryGetBuildPath(typeNode.Path, def.LastCompiledVersion ?? typeNode.Version,
                def.LatestAssemblyPath, def.LatestAssemblyMvid)
            .Take(1)
            .Select(p => !string.IsNullOrEmpty(p));
    }

    /// <summary>
    /// The overlay self-heal's recycle action — what <see cref="ArmOverlaySelfHeal"/> calls when
    /// the NodeType reaches a usable build.
    ///
    /// <para>🚨 <b>It recycles AFTER the work the instance has already accepted</b> (#5356). The
    /// watcher is armed in <c>WithInitialization</c> and, with no type node in hand
    /// (<c>typeVersionAtOverlay</c> null), fires on the FIRST usable replay of the type stream,
    /// often before the instance's <c>[DataContextInit, MeshNodeInit]</c> gates open. A
    /// <see cref="DisposeRequest"/> posted then bypasses those gates and the disposal discards every
    /// request parked behind them. Measured on memex-cloud 2026-09-22: <c>Deployments/build</c>
    /// discarded a cache client's two <c>SubscribeRequest</c>s and its <c>UnsubscribeRequest</c>.
    /// <see cref="HubSelfRecycleExtensions.RecycleSelfAfterAcceptedWork"/> queues the decision
    /// behind the gates instead, so the parked work runs first and the recycle still happens.</para>
    ///
    /// <para>🚨 Named, not anonymous (#3510): a self-posted DisposeRequest reads as "a rebind or
    /// self-heal recycle" (three posters, one sentence), and telling them apart cost that issue six
    /// occurrences.</para>
    /// </summary>
    internal static Action OverlaySelfHealRecycle(
        IMessageHub instanceHub, string nodeType, ILogger? logger)
        => () => instanceHub.RecycleSelfAfterAcceptedWork(
            "Overlay self-heal: the instance is bound to an "
            + $"overlay of NodeType '{nodeType}' that its own "
            + "watcher found stale, so the hub is recycled to "
            + "re-bind against the current build",
            logger);

    /// <summary>
    /// Self-healing wrap for a HEALTHY per-instance binding whose assembly has since been
    /// superseded — the fix for the memex 2026-08-12 deploy, where a GitSync update recompiled
    /// three NodeTypes successfully and every instance kept executing the PREVIOUS assembly.
    ///
    /// <para>🚨 This is the case nobody was watching, precisely because it is the case that
    /// WORKED. Every <see cref="WithOverlaySelfHeal"/> call site is a DEGRADED branch — error
    /// overlay, slow-path timeout, unresolved pin, missing bytes, ABI-stale, compiling. An
    /// instance that successfully bound a good assembly got no watcher at all, so when its type
    /// later published a NEW build there was nothing to tell it: the binding is cached for the
    /// grain's lifetime by the <see cref="EnrichWithNodeType"/> re-enrichment short-circuit, and
    /// only idle-deactivation or a manual recycle ever replaced it.</para>
    ///
    /// <para><b>What made it costly is that every signal said the deploy had landed.</b> The
    /// NodeType reported <c>CompilationStatus.Ok</c>, a fresh <c>LastCompileSucceededAt</c>, a new
    /// <c>LatestAssemblyPath</c>, and <c>CompiledSources</c> equal to <c>CurrentSourceVersions</c>;
    /// the source nodes read current; the type's own <c>Tests</c> area rendered green — while
    /// executing the old code. The only way to see it from outside was to look for a string the
    /// deploy had changed. <see cref="NodeTypeRecompileExtensions"/> closes the half where the
    /// recompile is never TRIGGERED; this closes the half where it succeeds and nobody rebinds.</para>
    ///
    /// <para><b>The gate is the ASSEMBLY IDENTITY, deliberately not the node Version.</b> A
    /// version gate is what failed here before (memex 2026-07-27: a recompile of an already-<c>Ok</c>
    /// type need not advance the version, so the watcher waited for a bump that never came, and
    /// <see cref="ArmOverlaySelfHeal"/> had to grow a grace timer to escape it). Comparing the
    /// published <see cref="NodeTypeDefinition.LatestAssemblyPath"/> against the one this instance
    /// actually bound is exact in both directions: it changes if and only if a different build was
    /// produced, so it cannot miss a deploy, and it cannot fire on an unrelated node write (a
    /// <c>RequestedReleaseAt</c> stamp, release notes, a pin edit). It also cannot hot-loop — after
    /// the recycle the instance re-enriches against the NEW path, which becomes the next watcher's
    /// baseline, so each published build costs each instance at most one self-recycle.</para>
    ///
    /// <para>Not armed when the type publishes no assembly path (nothing to compare) or when no hub
    /// configuration will be composed — the same null-config carve-out
    /// <see cref="WithOverlaySelfHeal"/> documents: routing keys the fail-fast NACK-fallback hub on
    /// a null <c>HubConfiguration</c>, and wrapping would swap fail-fast for a bare hub that
    /// ignores typed requests.</para>
    /// </summary>
    /// <param name="bound">The enriched node, already bound to <paramref name="boundAssemblyPath"/>.</param>
    /// <param name="meshHub">The mesh hub, source of the NodeType stream.</param>
    /// <param name="nodeType">The NodeType path this instance is bound to.</param>
    /// <param name="boundAssemblyPath">
    /// The <see cref="NodeTypeDefinition.LatestAssemblyPath"/> in force when this instance bound —
    /// the identity a later publication is compared against.
    /// </param>
    /// <param name="meshConfiguration">Used only for the null-config carve-out above.</param>
    /// <param name="logger">Best-effort diagnostics.</param>
    /// <param name="publishedAssemblyMvid">
    /// <see cref="NodeTypeDefinition.LatestAssemblyMvid"/> — the identity of the bytes the type
    /// says it published. Null on a node stamped before that field existed.
    /// </param>
    /// <param name="boundAssemblyMvid">
    /// 🚨 The MVID of the bytes this instance ACTUALLY BOUND, read from the local file
    /// (<see cref="ServedBuildIdentity.OfFile"/>). This is the half the path comparison above
    /// cannot supply: the store key is <c>(nodeTypePath, LastCompiledVersion)</c> and each pod
    /// resolves it through its own local cache, so an instance can sit on a DIFFERENT build at the
    /// SAME path — the #2471 state, in which the node reads <c>Ok</c>, the banner stayed empty, and
    /// six recycles changed nothing. Null when the file could not be read; a null on either side is
    /// "unknown" and never fires.
    /// </param>
    internal static MeshNode WithStaleAssemblySelfHeal(
        MeshNode bound,
        IMessageHub meshHub,
        string nodeType,
        string? boundAssemblyPath,
        MeshConfiguration meshConfiguration,
        ILogger? logger,
        string? publishedAssemblyMvid = null,
        string? boundAssemblyMvid = null)
    {
        // Nothing published to compare against, or nothing that would compose a configuration:
        // leave the node exactly as it is.
        if (string.IsNullOrEmpty(boundAssemblyPath)
            || (bound.HubConfiguration is null && meshConfiguration.DefaultNodeHubConfiguration is null))
            return bound;

        var baseConfig = bound.HubConfiguration;
        Func<MessageHubConfiguration, MessageHubConfiguration> withWatcher = config =>
            (baseConfig is null ? config : baseConfig(config))
                // 🚨 AddLayout APPENDS (LayoutExtensions.AddLayout) — it cannot replace the
                // instance's own views the way WithCompilationErrorOverlay replaces the whole
                // HubConfiguration. That is deliberate: an instance on a superseded assembly is
                // FULLY FUNCTIONAL, so the newer build is an adornment above its content, never a
                // page that takes its content away. Writes the sidecar area $Banner; see
                // StaleBuildBanner for why a wrapper is impossible here.
                .AddLayout(layout => layout.WithRenderer(_ => true, StaleBuildBanner.Render))
                // The same offer as a ONE-ENTRY menu ($Menu:Update): the portal's top-bar Update
                // button. Present iff a newer build is available; see StaleBuildBanner.UpdateMenuItems.
                .AddNodeMenuItems(StaleBuildBanner.UpdateMenuContext, StaleBuildBanner.UpdateMenuProvider)
                // …and the press is decided HERE, by the hub, at the moment it arrives
                // (UpdateToNewestBuildExtensions): it claims the offer and recycles itself only while
                // stale, so a stale snapshot or a second overlapping press recycles nothing.
                .WithHandler<UpdateToNewestBuildRequest>(StaleBuildBanner.HandleUpdateToNewestBuild)
                .WithInitialization(instanceHub =>
                {
                    // Fire-and-forget, exactly as the overlay watcher: a watcher that cannot be
                    // armed must never fault hub initialization — the worst case is the pre-fix
                    // world ("a manual recycle picks up the new build"), never a dead instance.
                    try
                    {
                        // The offer the banner renders. Created BEFORE the watcher and hung on the
                        // hub so StaleBuildBanner.Render can find it on the first area render;
                        // seeded null so an instance on the current build shows nothing at all.
                        // Set() owns its disposal ("Disposed with the hub" — IMessageHub.Set), so
                        // no separate RegisterForDisposal for the subject.
                        // 🚨 SEEDED WITH THE VERDICT, not unconditionally null (#2471). If the
                        // bytes this instance just bound are not the bytes the type says it
                        // published, that is true AT BIND TIME — there is no later publication to
                        // wait for, which is exactly why the watcher below (which only ever fires
                        // on an incoming emission) stayed silent through 30+ minutes and six
                        // recycles while memex served old code under a green Ok. The comparison is
                        // taken once, here, and it is what makes the claim CHECKABLE at all.
                        var served = ServedBuildIdentity.Mismatch(
                            publishedAssemblyMvid, boundAssemblyMvid, nodeType);
                        if (served is not null)
                            // LogError, not Warning: a portal serving a build nobody published is
                            // an integrity failure, and the whole cost of #2471 was that NOTHING
                            // said so — every surface reported success.
                            logger?.LogError(
                                "Served build is NOT the published build for instance "
                                + "'{InstancePath}': {Detail}", instanceHub.Address, served);
                        instanceHub.Set(new BehaviorSubject<StaleBuildOffer?>(
                            served is null
                                ? null
                                : new StaleBuildOffer(nodeType, boundAssemblyPath, boundAssemblyPath)
                                {
                                    Kind = StaleBuildKind.ServedBuildIsNotPublished,
                                    PublishedAssemblyMvid = publishedAssemblyMvid,
                                    BoundAssemblyMvid = boundAssemblyMvid,
                                }));
                        instanceHub.RegisterForDisposal(ArmStaleAssemblySelfHeal(
                            meshHub.GetWorkspace().GetMeshNodeStream(nodeType),
                            instanceHub, nodeType, boundAssemblyPath, logger,
                            boundAssemblyMvid: boundAssemblyMvid,
                            guards: NodeTypeCompilationHelpers.GuardsOf(meshHub),
                            // Deployment policy, resolved off the MESH hub's configuration: a
                            // production portal opts into convergence (auto-recycle), everything
                            // else keeps the offer. See AutoRecycleConfigKey.
                            autoRecycle: AutoRecycleOnStaleBuild(meshHub),
                            // MeshWeaver#9604: the mesh learns that the bound record is superseded.
                            onNewerBuildPublished: meshHub.ServiceProvider
                                .GetService<MeshWeaver.Mesh.Services.IMeshContentTypeRegistry>() is { } contentTypes
                                ? mvid => contentTypes.NoteNewerBuildPublished(nodeType, mvid)
                                : null,
                            onSourceAhead: meshHub.ServiceProvider
                                .GetService<MeshWeaver.Mesh.Services.IMeshContentTypeRegistry>() is { } registry
                                ? (mvid, ahead) => registry.NoteSourceAhead(nodeType, mvid, ahead)
                                : null));
                    }
                    catch (Exception ex)
                    {
                        logger?.LogWarning(ex,
                            "Stale-assembly self-heal: could not arm the NodeType watcher for '{NodeType}' on instance '{InstancePath}'",
                            nodeType, instanceHub.Address);
                    }
                });
        return bound with { HubConfiguration = withWatcher };
    }

    /// <summary>
    /// Whether the live source of a NodeType is KNOWN to have moved past the build its record names.
    /// <see cref="NodeTypeDefinition.IsDirty"/> alone is not that: it also reads true when the
    /// build's own source snapshot was never recorded, which compares nothing. A
    /// <see cref="BuildProvenance.StaleAdopted"/> build has no snapshot either, but only because the
    /// adoption established that the source is ahead of it.
    /// </summary>
    internal static bool IsSourceAheadOfBuild(NodeTypeDefinition definition) =>
        definition.BuildProvenance == BuildProvenance.StaleAdopted
        || (definition.CompiledSources is { Count: > 0 } && definition.IsDirty);

    /// <summary>
    /// Watcher core of <see cref="WithStaleAssemblySelfHeal"/>, split out so the firing contract is
    /// unit-testable without building a hub (<c>StaleAssemblySelfHealWatcherTest</c>). Fires exactly
    /// ONCE (<c>Take(1)</c>) when the NodeType publishes a USABLE build whose
    /// <see cref="NodeTypeDefinition.LatestAssemblyPath"/> differs from
    /// <paramref name="boundAssemblyPath"/> — publishing the <see cref="StaleBuildOffer"/> banner
    /// by default, or posting the self-<see cref="DisposeRequest"/> when the deployment opted into
    /// convergence (<paramref name="autoRecycle"/>, from <see cref="AutoRecycleConfigKey"/>).
    ///
    /// <para>Unsettled states, non-<see cref="NodeTypeDefinition"/> content, and republications of
    /// the SAME assembly are ignored — the last of those is what keeps an unrelated node write from
    /// bouncing every instance of the type. Errors are logged, never rethrown: best-effort by
    /// design.</para>
    /// </summary>
    internal static IDisposable ArmStaleAssemblySelfHeal(
        IObservable<MeshNode> typeStream,
        IMessageHub instanceHub,
        string nodeType,
        string boundAssemblyPath,
        ILogger? logger,
        IScheduler? scheduler = null,
        NodeTypeCompilationHelpers.BuildGuards? guards = null,
        bool autoRecycle = false,
        string? boundAssemblyMvid = null,
        Action<string?>? onNewerBuildPublished = null,
        Action<string?, bool>? onSourceAhead = null)
        // 🚨 ContentAs, never `is NodeTypeDefinition` (#1669): the type node reaches this stream
        // in UN-MATERIALIZED JSON shape whenever the publication just crossed a sync stream — the
        // normal shape for exactly the emission this watcher exists to catch. A CLR type test is
        // blind there, so the watcher ignored the new build and the instance served its stale
        // (worst case zero-areas) activation until a manual recycle — the ThinkInStreams/Subscribe
        // + post-roll Store shape. Same divergence class the settle-gate's own doc comment
        // convicts; typed content short-circuits in ContentAs, so the materialized path pays
        // nothing.
        => typeStream
            // Deserialize ONCE per emission — the Subscribe below reuses the recovered definition
            // (a second ContentAs would also duplicate its degraded-content warning logs).
            .Select(t => (Node: t,
                Def: t?.ContentAs<NodeTypeDefinition>(instanceHub.JsonSerializerOptions, logger)))
            // 🚨 The source moves BEFORE a build is published, and a write may land in between
            // (MeshWeaver#9604): every emission says whether the recorded build is behind it.
            .Do(x =>
            {
                if (x.Def is { } recorded)
                    onSourceAhead?.Invoke(recorded.LatestAssemblyMvid, IsSourceAheadOfBuild(recorded));
            })
            // 🚨 EITHER identity may differ, and the second one is the whole of #2471. A PATH is a
            // store key — (nodeTypePath, LastCompiledVersion), resolved per pod through a local
            // cache — so a republication at the SAME key with different bytes is invisible to the
            // path test, and that is the state in which a portal served stale code while reporting
            // Ok through six recycles. The MVID test is added, never substituted: a legacy node
            // carries no published MVID and must keep healing on the path exactly as before.
            .Where(x => x.Def is { } d
                && NodeTypeCompilationHelpers.HasUsableBuild(x.Node!, d, guards)
                && !string.IsNullOrEmpty(d.LatestAssemblyPath)
                && (!string.Equals(d.LatestAssemblyPath, boundAssemblyPath, StringComparison.Ordinal)
                    || ServedBuildIdentity.Mismatch(
                        d.LatestAssemblyMvid, boundAssemblyMvid, nodeType) is not null))
            // 🚨 Told AT ONCE, before the settle window (MeshWeaver#9604): from the moment a newer
            // build is published, content carrying a member the bound build lacks is one that build
            // ADDED, and the mesh must keep it rather than narrow it through the bound record — the
            // installer writes the package's nodes inside the very window the throttle waits out.
            // Only a PATH advance is a newer build; a same-path mismatch is a report, never one. That
            // holds because the assembly store is CONTENT-ADDRESSED (2026-10-03): the path carries the
            // bytes' hash, so a newer build can never be published in place at the bound path.
            .Do(x =>
            {
                if (onNewerBuildPublished is not null
                    && x.Def is { } published
                    && !string.Equals(published.LatestAssemblyPath, boundAssemblyPath, StringComparison.Ordinal))
                    onNewerBuildPublished(published.LatestAssemblyMvid);
            })
            // 🚨 Wait for the type to stop publishing — see AssemblySettleWindow. An install
            // publishes twice (type, then its Source/) while instances are being read, and
            // recycling on each one disposes hubs mid-read.
            .Throttle(AssemblySettleWindow, scheduler ?? Scheduler.Default)
            .Take(1)
            .Subscribe(
                x =>
                {
                    var published = x.Def?.LatestAssemblyPath;
                    // 🚨 A SAME-PATH difference is not a build to converge ON, it is a build
                    // MISMATCH to report (#2471). The path is a store key; if it did not move, a
                    // recycle re-resolves the same key from the same local cache and lands on the
                    // same bytes — which is precisely what was measured on memex six times over
                    // while every surface reported success. So the auto-recycle branch below is
                    // skipped here: converging on nothing would consume the Take(1) and leave the
                    // instance in the same state with its one shot spent, and the banner never
                    // shown.
                    var samePath = string.Equals(
                        published, boundAssemblyPath, StringComparison.Ordinal);
                    if (samePath)
                        logger?.LogError(
                            "Served build is NOT the published build for instance '{InstancePath}': "
                            + "{Detail}", instanceHub.Address,
                            ServedBuildIdentity.Mismatch(
                                x.Def?.LatestAssemblyMvid, boundAssemblyMvid, nodeType));

                    // 🚨 The DEPLOYMENT decides between the two terminal behaviours
                    // (AutoRecycleConfigKey):
                    //
                    // CONVERGE (production portals): post the self-DisposeRequest, so the update
                    // that published this build ENDS with every instance serving it. This is the
                    // pre-banner behaviour, re-admitted only behind the guards that did not exist
                    // when it was removed — the assembly-path gate, the settle-window throttle,
                    // and Take(1) — so a publish burst costs each instance at most ONE recycle,
                    // and an unrelated node write costs nothing. Without it, prod after a package
                    // update is a mixture of old and new assemblies for as long as viewers do not
                    // click (the 2026-08-25 Store outage).
                    if (autoRecycle && !samePath)
                    {
                        logger?.LogInformation(
                            "Stale-build convergence: NodeType '{NodeType}' published a new build ('{Published}' supersedes '{Bound}') — auto-recycling instance '{InstancePath}' ({ConfigKey}=true)",
                            nodeType, published, boundAssemblyPath, instanceHub.Address,
                            AutoRecycleConfigKey);
                        // 🚨 Named (#3510) — see the rebind watcher: the three self-posting
                        // recyclers were indistinguishable in the victim's own log.
                        // Queued behind the instance's own initialization gates, like the
                        // overlay self-heal (#5356): the work it already accepted runs first —
                        // and, like the module swap wave (#7324), never in the middle of a step
                        // the hub has in flight.
                        RecycleSelfWhenNoStepInFlight(instanceHub,
                            $"Stale-build convergence ({AutoRecycleConfigKey}=true): "
                            + $"NodeType '{nodeType}' published build '{published}', "
                            + $"superseding the bound '{boundAssemblyPath}'",
                            logger);
                        return;
                    }

                    logger?.LogInformation(
                        "Stale-build offer: NodeType '{NodeType}' published a new build ('{Published}' supersedes '{Bound}') — offering instance '{InstancePath}' a recycle",
                        nodeType, published, boundAssemblyPath, instanceHub.Address);
                    // 🚨 OFFER as the DEFAULT. The unconditional self-DisposeRequest that once
                    // lived here recycled every live instance on every publish — publication
                    // frequency became restart frequency, and a user mid-edit lost their hub
                    // without asking. Publishing the offer instead puts a banner above the
                    // instance's (still working) content and lets the user choose. Stated
                    // consequence: an instance whose viewer never clicks keeps serving the OLDER
                    // assembly indefinitely — safe, since that build worked, but "published" no
                    // longer implies "every instance is running it"; a deployment whose invariant
                    // is convergence opts into the branch above instead.
                    // 🚨 The KIND follows which identity moved. A republication at the SAME path
                    // whose bytes differ is not "a newer build is available, recycle to pick it
                    // up" — the recycle re-binds the same local copy — so it must not be offered
                    // as one (#2471). Only a genuine path advance earns the recycle link.
                    instanceHub.Get<BehaviorSubject<StaleBuildOffer?>>()
                        ?.OnNext(new StaleBuildOffer(nodeType, published, boundAssemblyPath)
                        {
                            Kind = samePath
                                ? StaleBuildKind.ServedBuildIsNotPublished
                                : StaleBuildKind.NewerBuildAvailable,
                            PublishedAssemblyMvid = x.Def?.LatestAssemblyMvid,
                            BoundAssemblyMvid = boundAssemblyMvid,
                        });
                },
                ex => logger?.LogWarning(ex,
                    "Stale-assembly self-heal watcher for NodeType '{NodeType}' (instance '{InstancePath}') faulted — falling back to manual Recycle",
                    nodeType, instanceHub.Address));

    /// <summary>
    /// The stale-build convergence recycle, held while the hub has a STEP in flight
    /// (<see cref="HubStepsInFlight"/>, MeshWeaver#7324) and posted the moment the last one ends.
    /// The same rule the live module swap wave applies (<c>ModuleLiveUpdater</c>): a long step (an
    /// agent round, a reload request's landing) is never torn down in its middle because a newer
    /// build was published. Idle — the common case — recycles at once, exactly as before.
    ///
    /// <para>A hub that starts to shut down for another reason first ends the wait at that instant
    /// (<see cref="IMessageHub.ShuttingDown"/>): its next activation binds the newest build anyway,
    /// so posting into the teardown would only add a delivery to account for. No poll, no clock.</para>
    /// </summary>
    internal static void RecycleSelfWhenNoStepInFlight(IMessageHub instanceHub, string reason, ILogger? logger)
    {
        var steps = instanceHub.Get<HubStepsInFlight>();
        if (steps is not { Count: > 0 })
        {
            instanceHub.RecycleSelfAfterAcceptedWork(reason, logger);
            return;
        }
        logger?.LogInformation(
            "Stale-build convergence: '{InstancePath}' has {Steps} step(s) in flight — its recycle is deferred until they end ({Reason})",
            instanceHub.Address, steps.Count, reason);
        instanceHub.RegisterForDisposal(steps.Idle()
            .TakeUntil(instanceHub.ShuttingDown)
            .Subscribe(
                _ => instanceHub.RecycleSelfAfterAcceptedWork(
                    reason + " (deferred until its in-flight step ended)", logger),
                ex => logger?.LogWarning(ex,
                    "Stale-build convergence: the deferred recycle of '{InstancePath}' could not be issued — it keeps the previous build until its next recycle",
                    instanceHub.Address)));
    }

    /// <summary>
    /// Watcher core of <see cref="WithOverlaySelfHeal"/>, split out so the
    /// firing contract is unit-testable without building a hub
    /// (<c>OverlaySelfHealWatcherTest</c>). It posts exactly ONE self-
    /// <see cref="DisposeRequest"/> (Take(1)) when the NodeType reaches a
    /// genuinely usable build (<c>NodeTypeCompilationHelpers.HasUsableBuild</c>),
    /// by EITHER route:
    /// <list type="bullet">
    ///   <item><b>Version advance</b> — a new build landed past
    ///     <paramref name="typeVersionAtOverlay"/>: heal immediately.</item>
    ///   <item><b>Grace</b> (<see cref="SelfHealGrace"/>) — the type is usable but its version
    ///     never moved. A recompile of an already-<c>Ok</c> type does NOT rewrite its node, so
    ///     after a pod restart the version equals the one captured at overlay time and the
    ///     version-only gate could never fire: the overlay stayed until someone restarted the
    ///     pods (memex, 2026-07-27). Re-reading after a delay heals it while keeping the
    ///     anti-hot-loop property — never instant, so an instance that still cannot build
    ///     recycles at most once per grace window.</item>
    ///   <item><b>Re-evaluation</b> (<see cref="ReEvaluationLadder"/>) — nothing arrives on
    ///     <paramref name="typeStream"/> AT ALL, so neither of the two routes above can ever be
    ///     evaluated against fresh state. This is the 2026-08-17 memex outage (issue #1814,
    ///     defect B): every course cover served a fault card for 1 h 24 m AFTER
    ///     <c>Store/Plugin</c> had compiled successfully on both pods, with no overlay and no
    ///     "did not settle" event logged in the preceding 30–40 minutes — nothing was retrying,
    ///     the card was simply cached on the instance hub and served. The mechanism is that both
    ///     routes above are PUSH-driven off the same stream whose silence produced the fault, so
    ///     the heal signal and the fault shared a single point of failure; the grace route's
    ///     re-subscribe replays the workspace's cached snapshot rather than re-reading anything.
    ///     <paramref name="reRead"/> breaks that: an AUTHORITATIVE one-shot read of the NodeType
    ///     node, on a widening ladder, that owes nothing to the stream.</item>
    /// </list>
    /// Unsettled states and non-<see cref="NodeTypeDefinition"/> content are ignored. Errors are
    /// logged, never rethrown — the watcher is best-effort by design.
    /// </summary>
    /// <param name="reRead">
    /// An AUTHORITATIVE one-shot read of the NodeType node — see
    /// <see cref="AuthoritativeTypeRead"/>, which resolves it from the mesh's query providers
    /// (storage) rather than from any cached stream. Null disables re-evaluation and restores the
    /// push-only behaviour, which is what a hub with no query core can offer.
    /// </param>
    /// <param name="budget">
    /// Spacing across hub lifetimes — see <see cref="OverlayHealBudget"/>. A self-heal disposes the
    /// hub that holds this watcher, so a pair whose re-enrichment faults again would otherwise
    /// re-arm at the first rung forever. Null applies no spacing.
    /// </param>
    /// <remarks>
    /// 🚨 Takes ONLY what the firing contract needs — <paramref name="instancePath"/> (logging),
    /// <paramref name="jsonOptions"/> (ContentAs), <paramref name="recycle"/> (the self-heal
    /// action) and <paramref name="reportStuck"/> (best-effort admin notify) — deliberately NOT a
    /// whole <c>IMessageHub</c>. <see cref="WithOverlaySelfHeal"/> is the one real caller and
    /// closes over the actual hub to build these; <c>OverlaySelfHealWatcherTest</c> is the reason
    /// the seam is this narrow: its non-converging-instance contract drives a synchronous,
    /// <c>TestScheduler</c>-timed recycle→dispose→re-arm loop across a SIMULATED hour, which a real
    /// hub's genuinely-async <c>Post</c> cannot do inline with a virtual clock, and AGENTS.md
    /// forbids standing in a mocked <c>IMessageHub</c> for it (Systemorph/MeshWeaver#1810).
    /// </remarks>
    internal static IDisposable ArmOverlaySelfHeal(
        IObservable<MeshNode> typeStream,
        string instancePath,
        JsonSerializerOptions jsonOptions,
        Action recycle,
        Action reportStuck,
        string nodeType,
        long? typeVersionAtOverlay,
        ILogger? logger,
        IScheduler? scheduler = null,
        NodeTypeCompilationHelpers.BuildGuards? guards = null,
        Func<IObservable<MeshNode?>>? reRead = null,
        OverlayHealBudget? budget = null,
        Func<MeshNode, NodeTypeDefinition, IObservable<bool>>? buildLoadable = null)
    {
        var clock = scheduler ?? Scheduler.Default;

        // 🚨 "Usable" means a build THIS process can load, not merely one the record names. While
        // a compile is in flight (Pending/Compiling) the record still carries the PREVIOUS
        // coordinates, and after a restart or a store purge those bytes may be gone: metadata-only
        // HasUsableBuild then reads true, the watcher recycles an instance that cannot bind yet, and
        // the hub dies mid-compile under its callers (Cornerstone SourceDocumentDataLoadingTest).
        // So an in-flight type is only a heal signal when the store holds its named bytes; otherwise
        // the emission is dropped and the heal waits for the compile to settle (a later emission, the
        // grace route or the re-read ladder). Settled types keep the metadata rule: a recycle there
        // re-resolves (and may refetch) the bytes.
        IObservable<bool> Loadable(MeshNode t, NodeTypeDefinition d)
            => buildLoadable is null
               || d.CompilationStatus is not (CompilationStatus.Pending or CompilationStatus.Compiling)
                ? Observable.Return(true)
                : Observable.Defer(() => buildLoadable(t, d))
                    .Take(1)
                    .DefaultIfEmpty(false)
                    .Catch<bool, Exception>(_ => Observable.Return(false));

        // ContentAs, never `is NodeTypeDefinition` — the #1669 blindness on un-materialized JSON
        // emissions; see ArmStaleAssemblySelfHeal's predicate note. Deserialize ONCE per node and
        // carry the definition with the verdict: a second ContentAs would also duplicate its
        // degraded-content warning logs.
        (NodeTypeDefinition? Def, bool Usable) Evaluate(MeshNode? t)
        {
            // 🚨 A PROVEN NON-DECLARATION is this watcher's NORMAL INPUT on the collision overlay
            // (#5264/#2231): the instance names a path something else occupies — the Store plugin
            // root at `Feedback` — so the watched stream is that occupant and every emission of it
            // is "not a NodeTypeDefinition". Handing it to ContentAs WITH the logger reported that
            // at Error as `As<NodeTypeDefinition> for Feedback could not recover value:
            // JsonException`, once per emission for the watcher's life: the incident fingerprint
            // #5008 removed from the probe and the slow path, re-emitted here, so the incident
            // could never go quiet however the instance was repaired. The collision was already
            // reported once, with both sides named, by whoever armed this watcher. The split is
            // IsProvablyNotADeclaration's own first clause — a node that DECLARES a NodeType other
            // than `NodeType` — so a real declaration (or one that leaves NodeType unset) still
            // converts WITH the logger and a genuine conversion fault on a NodeType stays loud.
            // Deciding on the declared type rather than calling the probe keeps this to ONE
            // conversion per emission, the contract stated above: a convertible occupant (untyped
            // JSON) still yields its definition exactly as before, and an unconvertible one is the
            // probe's conviction, now reached without a second pass.
            var declaresAnotherType = t is not null
                && !string.IsNullOrEmpty(t.NodeType)
                && !string.Equals(t.NodeType, MeshNode.NodeTypePath, StringComparison.OrdinalIgnoreCase);
            var def = t?.ContentAs<NodeTypeDefinition>(jsonOptions, declaresAnotherType ? null : logger);
            return (def, def is not null
                && NodeTypeCompilationHelpers.HasUsableBuild(t!, def, guards));
        }

        // 🚨 A FAULTED type stream must not KILL the watcher (#1701, point 4). `typeStream` is the
        // shared MeshNodeStreamCache handle, and while the NodeType's owner is being recycled — or
        // when the type does not exist on this replica AT ALL (the `Store/Plugin` case in the
        // issue: `DeliveryFailureException: No node found at 'Store/Plugin'`) — the cache classifies
        // that as a negative and forwards OnError to every subscriber. Rx `Merge` propagates a fault
        // from ANY source and unsubscribes ALL of them, so one such error tore down `advanced`,
        // `graced` AND the re-read ladder together and hit the terminal `ex =>` arm: the watcher was
        // dead from birth, and "self-heal on type arrival" silently did not exist for exactly the
        // state it is there to watch out of.
        //
        // Switching to `Never` on a fault — rather than `Empty` — stops this stream delivering
        // without COMPLETING the merge, so the RE-EVALUATION ladder below (built for precisely this
        // "the type is not readable from here yet" case, and already Catch-guarded per rung) keeps
        // running and can still heal. Not a swallow: the fault is logged, and the ladder is the
        // mechanism that reaches the verdict the stream could not deliver. Not a poller either — the
        // ladder's own budget/spacing is unchanged.
        var guardedTypeStream = typeStream.Catch<MeshNode, Exception>(ex =>
        {
            logger?.LogWarning(ex,
                "Overlay self-heal: the NodeType stream for '{NodeType}' (instance '{InstancePath}') faulted — "
                + "the type is not readable from here right now (absent on this replica, or its owner is "
                + "recycling). The watcher stays armed and heals through the re-read ladder instead of dying.",
                nodeType, instancePath);
            return Observable.Never<MeshNode>();
        });

        var usable = guardedTypeStream
            .Select(t => (Node: t, Verdict: Evaluate(t)))
            .Where(x => x.Verdict.Usable)
            .SelectMany(x => Loadable(x.Node, x.Verdict.Def!).Where(ok => ok).Select(_ => x.Node));

        // FAST path — the version advanced past the overlay: a genuinely NEW build landed, heal now.
        var advanced = usable.Where(t =>
            typeVersionAtOverlay is null || t.Version > typeVersionAtOverlay.Value);

        // GRACE path — the version NEVER advances. A recompile of an already-`Ok` type does not
        // rewrite its node, so after a pod restart the type reports a usable build at the SAME
        // version the overlay captured. The old version-only gate could then never fire, and the
        // overlay was permanent until someone restarted the pods — the memex 2026-07-27 outage
        // (Store/Plugin stuck at v796 all day; compile SUCCEEDED at 20:47:35 and every plugin root
        // still rendered "did not settle" until a scale-to-zero; five recycles did nothing, because
        // each re-activation re-armed the same unsatisfiable predicate).
        //
        // So: re-read the type AFTER a grace window and heal if it is usable by then. The delay is
        // what keeps the original anti-hot-loop guarantee — an instance that overlays again because
        // it STILL cannot build recycles at most once per grace period instead of spinning.
        var graced = Observable
            .Timer(SelfHealGrace, clock)
            .SelectMany(_ => usable.Take(1));

        // RE-EVALUATION path — THE fix for issue #1814 defect B. Both routes above are fed by
        // typeStream, so a stream that goes permanently silent (a cross-process write the reader's
        // mirror is never told about; nothing to notify a workspace snapshot that it is stale)
        // leaves the fault card cached on the instance hub with nothing anywhere retrying. A fault
        // card must not outlive its cause, and it must not depend for its clearing on the very
        // signal path whose failure produced it — so this route RE-READS the NodeType from the
        // mesh's query providers, on its own clock, owing the stream nothing.
        //
        // Bounded by construction, because the naive shape (re-probe per render) amplifies load
        // exactly when the mesh is already struggling: ONE read per rung of a widening ladder
        // (ReEvaluationLadder, then ReEvaluationCeiling for ever), each capped by
        // ReEvaluationReadTimeout, serialised with Concat so a slow read can never overlap the
        // next rung. A faulted read is logged and skipped, never terminal — giving up is how the
        // card latched in the first place.
        var reEvaluated = reRead is null
            ? Observable.Empty<MeshNode>()
            : Observable
                .Generate(
                    initialState: 0,
                    condition: _ => true,
                    iterate: attempt => attempt + 1,
                    resultSelector: attempt => attempt,
                    timeSelector: ReEvaluationDelay,
                    scheduler: clock)
                .Select(attempt => Observable
                    .Defer(() => reRead().Take(1).Timeout(ReEvaluationReadTimeout, clock))
                    .DefaultIfEmpty(null)
                    .Catch<MeshNode?, Exception>(ex =>
                    {
                        // A read that could not be answered is not a verdict — the ladder simply
                        // asks again at the next rung.
                        logger?.LogWarning(ex,
                            "Overlay self-heal: re-read #{Attempt} of NodeType '{NodeType}' for stuck instance '{InstancePath}' faulted ({ExceptionType}) — retrying at the next rung",
                            attempt + 1, nodeType, instancePath, ex.GetType().Name);
                        return Observable.Return<MeshNode?>(null);
                    })
                    .Select(t => (Node: t, Verdict: Evaluate(t)))
                    .Do(x => ReportReEvaluation(attempt, x.Node, x.Verdict)))
                .Concat()
                .Where(x => x.Verdict.Usable)
                .SelectMany(x => Loadable(x.Node!, x.Verdict.Def!).Where(ok => ok).Select(_ => x.Node!));

        var healed = 0;
        var heal = advanced
            .MergeInline(graced)
            .MergeInline(reEvaluated)
            .Take(1)
            // Spacing, not suppression: the heal signal is DEFERRED to the budget's earliest
            // instant, never dropped. A first heal is un-delayed; a pair that keeps re-overlaying
            // after its own recycle backs off instead of spinning at the first rung.
            .SelectMany(t =>
            {
                var now = clock.Now;
                var earliest = budget?.EarliestHeal(instancePath, nodeType, now) ?? now;
                if (earliest <= now)
                    return Observable.Return(t);
                // NON-CONVERGENCE, SAID OUT LOUD. Reaching here means this instance has already
                // recycled itself off this type's overlay and is stuck on it again.
                logger?.LogWarning(
                    "Overlay self-heal: instance '{InstancePath}' is stuck on NodeType '{NodeType}' AGAIN after {Heals} self-heal(s) — the type reports a usable build but the instance cannot bind it. Deferring the next recycle by {Delay:0}s.",
                    instancePath, nodeType, budget?.HealsSoFar(instancePath, nodeType, now) ?? 0,
                    (earliest - now).TotalSeconds);
                return Observable.Timer(earliest - now, clock).Select(_ => t);
            })
            .Take(1)
            .Subscribe(
                t =>
                {
                    Interlocked.Exchange(ref healed, 1);
                    var heals = budget?.RecordHeal(instancePath, nodeType, clock.Now) ?? 1;
                    logger?.LogInformation(
                        "Overlay self-heal: NodeType '{NodeType}' reached a usable build (version {Version}, at-overlay {VersionAtOverlay}, self-heal #{Heals}) — recycling stuck instance '{InstancePath}'",
                        nodeType, t.Version, typeVersionAtOverlay, heals, instancePath);
                    // The RecycleLayoutArea idiom: the hub disposes itself, the
                    // grain deactivates, and the next access re-enriches from
                    // scratch against the now-usable NodeType.
                    recycle();
                },
                ex => logger?.LogWarning(ex,
                    "Overlay self-heal watcher for NodeType '{NodeType}' (instance '{InstancePath}') faulted — falling back to manual Recycle",
                    nodeType, instancePath));

        void ReportReEvaluation(
            int attempt, MeshNode? typeNode, (NodeTypeDefinition? Def, bool Usable) verdict)
        {
            if (verdict.Usable)
                return;
            var status = typeNode is null
                ? "(no node at that path)"
                : verdict.Def is { } d
                    ? $"status {d.CompilationStatus?.ToString() ?? "(none)"}, assembly {d.LatestAssemblyPath ?? "(none)"}, framework {d.CompiledFrameworkVersion ?? "(none)"}"
                    : "(content is not a NodeTypeDefinition)";
            // Inside the ladder this is the expected "still building" case; once the ladder has
            // reached its ceiling the fault is no longer transient and has to be visible at
            // production log levels.
            if (attempt + 1 >= ReEvaluationLadder.Length)
                logger?.LogWarning(
                    "Overlay self-heal: re-read #{Attempt} of NodeType '{NodeType}' STILL reports no usable build — instance '{InstancePath}' is still serving the fallback card [{Status}]",
                    attempt + 1, nodeType, instancePath, status);
            else
                logger?.LogInformation(
                    "Overlay self-heal: re-read #{Attempt} of NodeType '{NodeType}' reports no usable build yet — instance '{InstancePath}' keeps the fallback card [{Status}]",
                    attempt + 1, nodeType, instancePath, status);
        }

        // AND IF IT DOES NOT HEAL, SAY SO. The 2026-07-27 outage was invisible from the inside:
        // no log line carried the overlay text, no notification was raised, and the first signal
        // was a user reporting a dead page. A page that is still serving the fallback well past
        // the heal window is a platform fault, so it now raises ONE admin-scoped notification
        // naming the type and the instance. Best-effort and self-contained: reporting can never
        // throw back onto the enrichment path.
        var report = Observable
            .Timer(StuckReportDelay, clock)
            .Subscribe(
                _ =>
                {
                    if (Volatile.Read(ref healed) != 0)
                        return;
                    reportStuck();
                },
                ex => logger?.LogWarning(ex,
                    "Overlay stuck-reporter for NodeType '{NodeType}' faulted", nodeType));

        return new CompositeDisposable(heal, report);
    }

    /// <summary>
    /// Raise ONE platform-admin notification for an instance still serving the compile fallback
    /// after the self-heal window — addressed to <see cref="NotificationService.PlatformAddressee"/>,
    /// whose RLS scopes it to platform admins (the same addressee <c>StartupErrorNotifier</c> and
    /// <c>NodeTypeCompileParkRegistry</c> use). Wrapped whole: an unavailable notification service,
    /// a failed write, anything — degrades to a log line and never disturbs rendering.
    ///
    /// <para>🚨 <b>The result MUST be subscribed.</b> <c>Dispatch</c> returns a COLD observable —
    /// the write happens on <c>Subscribe</c>, not on the call — and this method discarded it, so
    /// the "stuck on a fallback page" notification was composed and never written, while the log
    /// line below claimed "platform admins notified". Two independent silences over one signal: the
    /// row was never created here, and #3216 meant the bell could not have read it if it had been.
    /// </para>
    /// </summary>
    private static void ReportStuckOverlayToAdmins(
        IMessageHub instanceHub, string nodeType, ILogger? logger)
    {
        try
        {
            var instance = instanceHub.Address.ToString();
            NotificationService.DispatchLocalizable(
                    instanceHub,
                    recipient: null,
                    mainNodePath: nodeType,
                    title: LocalizableText.Keyed(
                        $"Type '{nodeType}' is serving a fallback page",
                        "notification.nodeType.fallbackPage.title", ("nodeType", nodeType)),
                    message: LocalizableText.Keyed(
                        $"The instance '{instance}' has been rendering the \"build did not settle\" "
                        + $"fallback for over {StuckReportDelay.TotalSeconds:0}s and did not self-heal. "
                        + "Its NodeType has no usable build on this pod. Users see a broken page until "
                        + "the type builds or the instance is recycled.",
                        "notification.nodeType.fallbackPage.body",
                        ("instance", instance), ("seconds", (int)StuckReportDelay.TotalSeconds)),
                    type: NotificationType.System,
                    targetNodePath: nodeType)
                .Subscribe(
                    _ => logger?.LogWarning(
                        "Overlay self-heal: instance '{InstancePath}' still stuck on NodeType '{NodeType}' after {Delay}s — platform admins notified",
                        instanceHub.Address, nodeType, StuckReportDelay.TotalSeconds),
                    ex => logger?.LogWarning(ex,
                        "Overlay self-heal: could not notify admins that '{InstancePath}' is stuck on '{NodeType}'",
                        instanceHub.Address, nodeType));
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex,
                "Overlay self-heal: could not notify admins that '{InstancePath}' is stuck on '{NodeType}'",
                instanceHub.Address, nodeType);
        }
    }

    /// <summary>
    /// How long an instance may keep serving the fallback before platform admins are told. Sits
    /// past <see cref="SelfHealGrace"/> so the notification means "self-heal already failed",
    /// not "healing is in progress".
    /// </summary>
    private static readonly TimeSpan StuckReportDelay = TimeSpan.FromSeconds(120);

    /// <summary>
    /// How long the self-heal waits before healing a stuck overlay on a type whose VERSION never
    /// advances (the post-restart recompile case). Long enough that a genuinely-still-broken
    /// instance cannot spin, short enough that a deploy heals itself well inside a support call.
    /// </summary>
    private static readonly TimeSpan SelfHealGrace = TimeSpan.FromSeconds(45);

    /// <summary>
    /// The widening ladder on which a stuck instance RE-READS its NodeType from the authoritative
    /// store — the bound on issue #1814's re-evaluation route. The first rung matches
    /// <see cref="SelfHealGrace"/>, so a deploy window that clears heals in the same time it
    /// always did; the rungs then widen so a fault that does not clear costs a shrinking number of
    /// reads per hour rather than a constant poll.
    ///
    /// <para>🚨 It is a LADDER, not a retry budget: past the last rung the interval holds at
    /// <see cref="ReEvaluationCeiling"/> for as long as the instance lives. Stopping would restore
    /// exactly the defect — a card that outlives its cause because something decided to stop
    /// looking — and one read per instance per ten minutes is not a poll worth capping. At the
    /// 2026-08-17 blast radius (12 latched instances) the steady state is 72 single-node reads an
    /// hour, against the 1 h 24 m of served fault cards it replaces.</para>
    /// </summary>
    private static readonly TimeSpan[] ReEvaluationLadder =
    [
        TimeSpan.FromSeconds(45),
        TimeSpan.FromSeconds(90),
        TimeSpan.FromMinutes(3),
        TimeSpan.FromMinutes(6),
    ];

    /// <summary>The interval the re-evaluation ladder holds at once its rungs are exhausted.</summary>
    private static readonly TimeSpan ReEvaluationCeiling = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Upper bound on ONE authoritative re-read. A read that does not answer is not a verdict — the
    /// ladder asks again at the next rung — but it must never pin the ladder, which is what an
    /// unbounded read on a wedged mesh hub would do.
    /// </summary>
    private static readonly TimeSpan ReEvaluationReadTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Delay before re-evaluation attempt <paramref name="attempt"/> (0-based).</summary>
    private static TimeSpan ReEvaluationDelay(int attempt) =>
        attempt < ReEvaluationLadder.Length ? ReEvaluationLadder[attempt] : ReEvaluationCeiling;

    /// <summary>
    /// An AUTHORITATIVE one-shot read of the NodeType node at <paramref name="nodeType"/>, or null
    /// when this host registers no query core (a unit-test hub) — in which case the overlay watcher
    /// keeps its push-only behaviour rather than pretending to re-evaluate.
    ///
    /// <para>🚨 The point is that it does NOT go through
    /// <c>meshHub.GetWorkspace().GetMeshNodeStream(nodeType)</c>. That stream is the one the
    /// enrichment slow path already read, and re-subscribing to it replays the workspace's cached
    /// snapshot — which, when the writer is another process and nothing tells this one its mirror
    /// is stale, is exactly the value that produced the fault card. Going to the query providers
    /// (storage) is what makes the re-evaluation independent of the failure it is recovering
    /// from. Runs as System, like every other infrastructure read on this path (the enrichment
    /// existence probe uses the same request shape).</para>
    /// </summary>
    internal static Func<IObservable<MeshNode?>>? AuthoritativeTypeRead(
        IMessageHub meshHub, string nodeType)
    {
        var queryCore = meshHub.ServiceProvider.GetService<IMeshQueryCore>();
        if (queryCore is null)
            return null;
        var accessService = meshHub.ServiceProvider.GetService<AccessService>();
        var options = meshHub.JsonSerializerOptions;
        var request = MeshQueryRequest.FromQuery($"path:{nodeType}") with
        {
            UserId = WellKnownUsers.System,
        };
        // 🚨 RunAsSystem, never `Observable.Using(() => access.ImpersonateAsSystem(), …)` (#1790):
        // that shape opens the AsyncLocal scope on the SUBSCRIBING thread and disposes it when the
        // query terminates — the owning hub's response thread — leaving the subscriber latched as
        // system-security. Here the subscriber is an instance hub's watcher, so the latch would sit
        // on a long-lived hub. RunAsSystem seals both ends inside one Subscribe; the whole cold
        // pipeline is composed INSIDE the work factory so its emission-time behaviour is unchanged.
        return () => accessService.RunAsSystem(() => queryCore
            .Query<MeshNode>(request, options)
            .Where(c => c.ChangeType is QueryChangeType.Initial or QueryChangeType.Reset)
            .Take(1)
            // Match the path EXACTLY: this answer decides whether an instance recycles, and a
            // ranked/fuzzy hit for a neighbouring node would recycle it against a build that is
            // not the one it is waiting for. No exact hit is simply "no answer" — the ladder asks
            // again rather than treating absence as news.
            .Select(c => c.Items.FirstOrDefault(
                n => string.Equals(n.Path, nodeType, StringComparison.OrdinalIgnoreCase))));
    }

    /// <summary>
    /// How long a NodeType must stop publishing before <see cref="ArmStaleAssemblySelfHeal"/> acts.
    ///
    /// <para>🚨 An INSTALL publishes more than once: the type node lands, compiles, and then its
    /// <c>Source/</c> lands and it compiles AGAIN, seconds apart — while its instances are being
    /// activated and read. Recycling on each publication put a <c>DisposeRequest</c> through hubs
    /// mid-read and broke <c>NodeRepoInstanceOrderingTest</c> 6 runs in 8 (measured; 8/8 green with
    /// the watcher disabled). Waiting for quiet collapses a burst into ONE recycle, after the burst
    /// — which is also what the watcher meant all along: "a NEW build superseded mine", not "the
    /// type is still settling".</para>
    ///
    /// <para>A real deploy publishes once and goes quiet, so it heals one window later — the deploy
    /// case this whole watcher exists for is unaffected in substance.</para>
    /// </summary>
    private static readonly TimeSpan AssemblySettleWindow = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Deployment opt-in that turns the stale-build OFFER into an automatic self-recycle: when a
    /// NodeType publishes a new usable build, instances converge onto it by themselves instead of
    /// waiting for a viewer to click the banner (<see cref="StaleBuildBanner"/>).
    ///
    /// <para>🚨 <b>Default OFF — the banner stays the default.</b> The auto-recycle this key
    /// re-enables was removed once because it fired per PUBLICATION: every instance of a type
    /// restarted on every publish, and a user mid-edit lost their hub. The guards that exist now
    /// make the opted-in behaviour a different animal: the gate is the published ASSEMBLY PATH
    /// (an unrelated node write cannot fire it), the <see cref="AssemblySettleWindow"/> collapses
    /// an install's publish burst into one recycle, and <c>Take(1)</c> bounds the cost at one
    /// recycle per bound assembly. A PRODUCTION portal sets this to <c>true</c> because its
    /// invariant is "after an update, everything serves the new build" (the 2026-08-25 Store
    /// outage: green recompiles, every instance banner-stale, the store page wedged until a manual
    /// recycle); an authoring/dev mesh keeps the default and decides per page.</para>
    /// </summary>
    public const string AutoRecycleConfigKey = "Modules:AutoRecycleOnStaleBuild";

    /// <summary>Reads <see cref="AutoRecycleConfigKey"/> off the hub's configuration — absent or
    /// unparseable means OFF, the banner default. Never throws.</summary>
    internal static bool AutoRecycleOnStaleBuild(IMessageHub hub)
    {
        try
        {
            var value = hub.ServiceProvider
                .GetService<Microsoft.Extensions.Configuration.IConfiguration>()?[AutoRecycleConfigKey];
            return bool.TryParse(value, out var parsed) && parsed;
        }
        catch
        {
            return false;
        }
    }

    /// <param name="activityPath">
    /// The NodeType's <see cref="NodeTypeDefinition.LastCompilationActivityPath"/>, when
    /// the caller has the type node in hand. Renders the same "View full compile log →"
    /// anchor the NodeType's OWN Overview offers — the broken INSTANCE page used to be the
    /// one place with no route to the diagnostics (#641). Null simply omits the link.
    /// </param>
    /// <remarks>
    /// 🚨 Returns the overlay DELTA ONLY. It must never compose
    /// <see cref="MeshConfiguration.DefaultNodeHubConfiguration"/> itself —
    /// <see cref="MeshNodeHubFactory"/> is the single owner of the default node chain and layers
    /// it UNDERNEATH whatever configuration the node carries. Composing it here as well ran every
    /// <c>ConfigureDefaultNodeHub</c> lambda TWICE on the overlay path; a lambda contributing a
    /// type source then produced two entries for one collection name and
    /// <c>DataContext.Initialize</c> FAILED HUB CREATION with
    /// <c>An item with the same key has already been added. Key: Approval</c> — production
    /// memex's <c>Doc</c> hub plus three further addresses in the plugin gate
    /// (Systemorph/MeshWeaver#1684). Repro: <c>DefaultNodeChainSingleApplicationTest</c>.
    /// </remarks>
    public static MeshNode WithCompilationErrorOverlay(
        MeshNode node,
        string nodeType,
        string? error,
        string? guidance = null,
        string? intro = null,
        string? callToAction = null,
        string? activityPath = null)
        // 🚨 The public signature is unchanged on purpose: an added optional parameter REPLACES a
        // method's signature, and a module bundle compiled against the old one would fail with
        // MissingMethodException. The keyed form (#7355) goes through the internal twin below.
        => WithKeyedCompilationErrorOverlay(node, nodeType, error, errorText: null,
            guidance, intro, callToAction, activityPath);

    /// <summary>
    /// <see cref="WithCompilationErrorOverlay"/> with the error's keyed form (#7355), rendered in the
    /// viewer's language when it reproduces <paramref name="error"/> (<see cref="KeyedTexts.Localize"/>).
    /// </summary>
    internal static MeshNode WithKeyedCompilationErrorOverlay(
        MeshNode node,
        string nodeType,
        string? error,
        System.Collections.Immutable.ImmutableList<KeyedText>? errorText,
        string? guidance = null,
        string? intro = null,
        string? callToAction = null,
        string? activityPath = null)
    {
        // Nothing to overlay: hand the node back untouched and let the factory apply the
        // default chain (exactly once) around whatever configuration it already carries.
        if (string.IsNullOrEmpty(error))
            return node;

        var overlay = CreateCompilationErrorConfiguration(error, guidance, intro, callToAction, activityPath, errorText);
        // Fallback-hub contract: the overlay hub serves what its default config CAN
        // (the error Overview layout, node data binding, Ping) — but everything else,
        // notably typed requests the broken assembly would have registered (which
        // arrive as RawJson and would otherwise be silently Ignored), is answered
        // with a CompilationFailed DeliveryFailure naming this NodeType. Callers get
        // a terminal OnError instead of parking forever.
        var nack = new UnhandledMessageNack(
            $"NodeType '{nodeType}' has no usable hub configuration for '{node.Path}': {error}",
            ErrorType.CompilationFailed,
            nodeType);
        Func<MessageHubConfiguration, MessageHubConfiguration> composed =
            config => overlay(config).Set(nack);
        return node with { HubConfiguration = composed };
    }

    /// <summary>
    /// The EXECUTE-TIME REFUSAL overlay (#2820): the instance activates, serves a page that says
    /// exactly why it is not running its type's code, and NACKs every typed request with
    /// <see cref="ErrorType.ExecutionRefused"/> naming the NodeType.
    ///
    /// <para>🚨 It is a sibling of <see cref="WithCompilationErrorOverlay"/> rather than a call
    /// into it for two reasons, both load-bearing. (1) The NACK must not read
    /// <see cref="ErrorType.CompilationFailed"/>: nothing failed to compile — a build exists and
    /// was rejected — and handing a caller a signal whose plain reading is the opposite of what
    /// happened is precisely the hour #2818 documents losing to a "settle timeout" that meant
    /// "never dispatched". (2) The copy is resolved through <c>host.Localize</c> at RENDER time,
    /// off the viewer's <c>AccessContext</c>, instead of being baked in English at enrichment
    /// time as the older overlay causes still are.</para>
    ///
    /// <para><see cref="WithCompilationErrorOverlay"/> keeps its exact signature: it has nine call
    /// sites whose wording contract <c>CompileErrorOverviewTest</c> pins, and threading two more
    /// optional parameters through it to serve one cause would put the localized path and the
    /// baked-English path in the same function — the shape that made every unnamed cause inherit
    /// "please correct the code" in the first place (#641).</para>
    /// </summary>
    internal static MeshNode WithExecutionRefusedOverlay(
        MeshNode node,
        string nodeType,
        string summary,
        (string Adopted, string Live) fingerprints,
        string? activityPath)
    {
        Func<MessageHubConfiguration, MessageHubConfiguration> overlay =
            config => config.AddLayout(layout =>
                layout.WithNodePage(MeshNodeLayoutAreas.OverviewArea, (host, _) =>
                    Observable.Return<UiControl?>(Controls.Stack
                        .WithStyle(CompilationErrorCardStyle)
                        .WithView(Controls.Markdown(BuildExecutionRefusedMarkdown(
                            (key, args) => host.Localize(key, args),
                            nodeType, fingerprints, activityPath)))),
                    ExecutionRefusedProvenance));

        var nack = new UnhandledMessageNack(
            $"{summary} {NodeTypeExecutionGate.RecoveryVerb}",
            ErrorType.ExecutionRefused,
            nodeType);
        return node with
        {
            HubConfiguration = config => overlay(config).Set(nack)
        };
    }

    /// <summary>
    /// The CLOSED-TYPE-SET overlay (<see cref="ClosedTypeSet"/>): the instance activates onto a page
    /// that says its type is not part of this image's type set, and every typed request is NACKed
    /// with <see cref="ErrorType.Rejected"/> naming the type — a deliberate policy refusal, never
    /// <see cref="ErrorType.CompilationFailed"/> (nothing was compiled, and the source may be fine)
    /// and never <c>Unavailable</c> (retrying cannot change the answer; only another image can).
    /// A sibling of <see cref="WithExecutionRefusedOverlay"/> for the same reasons: its own NACK
    /// classification, and copy resolved through <c>host.Localize</c> at render time.
    /// </summary>
    internal static MeshNode WithClosedTypeSetOverlay(MeshNode node, string nodeType, string refusal)
    {
        Func<MessageHubConfiguration, MessageHubConfiguration> overlay =
            config => config.AddLayout(layout =>
                layout.WithNodePage(MeshNodeLayoutAreas.OverviewArea, (host, _) =>
                    Observable.Return<UiControl?>(Controls.Stack
                        .WithStyle(CompilationErrorCardStyle)
                        .WithView(Controls.Markdown(BuildClosedTypeSetMarkdown(
                            (key, args) => host.Localize(key, args), nodeType)))),
                    ClosedTypeSetProvenance));
        var nack = new UnhandledMessageNack(refusal, ErrorType.Rejected, nodeType);
        return node with { HubConfiguration = config => overlay(config).Set(nack) };
    }

    /// <summary>
    /// The OCCUPIED-PATH overlay (#10231): the instance names a NodeType path that a node which is
    /// not a type declaration holds. A sibling of <see cref="WithClosedTypeSetOverlay"/> for the same
    /// reason: the copy is resolved through <c>host.Localize</c> at RENDER time, off the viewer's
    /// locale — and its own copy, because nothing failed to compile. The NACK keeps the English
    /// sentence and the classification callers already see: it is the wire/log form.
    /// </summary>
    internal static MeshNode WithPathOccupiedOverlay(MeshNode node, string nodeType, MeshNode occupant)
    {
        var (occupantPath, occupantType, instancePath) = (occupant.Path, occupant.NodeType ?? "", node.Path);
        Func<MessageHubConfiguration, MessageHubConfiguration> overlay =
            config => config.AddLayout(layout =>
                layout.WithNodePage(MeshNodeLayoutAreas.OverviewArea, (host, _) =>
                    Observable.Return<UiControl?>(Controls.Stack
                        .WithStyle(CompilationErrorCardStyle)
                        .WithView(Controls.Markdown(BuildPathOccupiedMarkdown(
                            (key, args) => host.Localize(key, args),
                            nodeType, occupantPath, occupantType, instancePath)))),
                    EmergencyPageProvenance));
        var nack = new UnhandledMessageNack(
            $"NodeType '{nodeType}' has no usable hub configuration for '{node.Path}': "
            + $"NodeType '{nodeType}' is not registered: {NodeTypeDeclarationProbe.Describe(occupant)} "
            + $"(referenced by instance '{node.Path}'). Point the instance's NodeType field at the "
            + $"declaration's real path, or move whatever occupies '{nodeType}' out of "
            + "the way. Activation cannot proceed.",
            ErrorType.CompilationFailed,
            nodeType);
        return node with { HubConfiguration = config => overlay(config).Set(nack) };
    }

    /// <summary>Localization key for the occupied-path overlay's headline — takes the NodeType path,
    /// the occupant's path, the occupant's NodeType and the instance path as <c>{0}</c>…<c>{3}</c>.</summary>
    internal const string PathOccupiedSummaryKey = "ui.pathOccupiedSummary";

    /// <summary>Localization key for the occupied-path overlay's lead-in.</summary>
    internal const string PathOccupiedIntroKey = "ui.pathOccupiedIntro";

    /// <summary>Localization key for the occupied-path overlay's guidance paragraph — takes the
    /// occupied path as <c>{0}</c>.</summary>
    internal const string PathOccupiedGuidanceKey = "ui.pathOccupiedGuidance";

    /// <summary>Localization key for the heading every localized overlay page carries.</summary>
    internal const string PageUnavailableHeadingKey = "ui.pageCannotBeDisplayed";

    /// <summary>The occupied-path page's markdown, every user-visible string from the catalog; the
    /// paths and the occupant's NodeType are identifiers and travel as arguments.</summary>
    internal static string BuildPathOccupiedMarkdown(
        Func<string, object?[], string> localize,
        string nodeType, string occupantPath, string occupantType, string instancePath)
        => BuildCompilationErrorMarkdownText(
            errorMessage: localize(PathOccupiedSummaryKey,
                [nodeType, occupantPath, occupantType, instancePath]),
            guidance: localize(PathOccupiedGuidanceKey, [nodeType]),
            intro: localize(PathOccupiedIntroKey, []),
            callToAction: "",
            heading: localize(PageUnavailableHeadingKey, []));

    /// <summary>Localization key for the closed-set overlay's headline — takes the NodeType path as <c>{0}</c>.</summary>
    internal const string ClosedTypeSetSummaryKey = "ui.closedTypeSetSummary";

    /// <summary>Localization key for the closed-set overlay's lead-in.</summary>
    internal const string ClosedTypeSetIntroKey = "ui.closedTypeSetIntro";

    /// <summary>Localization key for the closed-set overlay's guidance paragraph.</summary>
    internal const string ClosedTypeSetGuidanceKey = "ui.closedTypeSetGuidance";

    /// <summary>The closed-set page's markdown, every user-visible string from the catalog.</summary>
    internal static string BuildClosedTypeSetMarkdown(Func<string, object?[], string> localize, string nodeType)
        => BuildCompilationErrorMarkdownText(
            errorMessage: localize(ClosedTypeSetSummaryKey, [nodeType]),
            guidance: localize(ClosedTypeSetGuidanceKey, []),
            intro: localize(ClosedTypeSetIntroKey, []),
            callToAction: localize(NoCodeChangeNeededKey, []),
            heading: localize(PageUnavailableHeadingKey, []));

    /// <summary>Why the closed-set overlay carries no provenance line — the card names the one fact a
    /// reader is chasing (the type is not in this image), which the node's own stamps do not describe.</summary>
    private static readonly NodePageProvenance ClosedTypeSetProvenance = NodePageProvenance.Declined(
        "The card names the refused type and why this image does not serve it; the node's own "
        + "Created/Updated stamps describe the instance, not the image's type set.");

    /// <summary>Localization key for the refusal overlay's headline sentence — takes the NodeType
    /// path, the bundle's source fingerprint and the live one as <c>{0}</c>/<c>{1}</c>/<c>{2}</c>.</summary>
    internal const string ExecutionRefusedSummaryKey = "ui.executionRefusedSummary";

    /// <summary>Localization key for the refusal overlay's lead-in.</summary>
    internal const string ExecutionRefusedIntroKey = "ui.executionRefusedIntro";

    /// <summary>Localization key for the refusal overlay's guidance paragraph.</summary>
    internal const string ExecutionRefusedGuidanceKey = "ui.executionRefusedGuidance";

    /// <summary>Localization key for the shared "this is not your code" lead-out.</summary>
    internal const string NoCodeChangeNeededKey = "ui.noCodeChangeNeeded";

    /// <summary>
    /// The compilation-IN-PROGRESS overlay: activates the instance hub immediately (instead of
    /// parking every delivery behind an in-flight compile until the caller's own timeout) with
    /// <list type="bullet">
    ///   <item>an Overview that renders the NodeType's LIVE progress page
    ///     (<see cref="NodeTypeLayoutAreas.CompileProgressView"/> — status, activity log,
    ///     compile-sweep queue) and redirects back to THIS instance once the type is Ok;</item>
    ///   <item>an <see cref="UnhandledMessageNack"/> with
    ///     <see cref="ErrorType.CompilationInProgress"/> + the NodeType path, so typed requests
    ///     fail fast with the cause (and area clients without the embed — see
    ///     <c>AreaErrorClassifier.TryGetCompilationInProgressNodeType</c> — swap to the type's
    ///     Progress area themselves);</item>
    ///   <item>the standard <see cref="WithOverlaySelfHeal"/> watcher, version-gated at the
    ///     in-flight type node: the compile's terminal write advances the version, the watcher
    ///     recycles this instance, and the next access enriches against the settled type.</item>
    /// </list>
    /// </summary>
    /// <remarks>
    /// 🚨 Like <see cref="WithCompilationErrorOverlay"/>, this returns the overlay DELTA ONLY —
    /// <see cref="MeshNodeHubFactory"/> owns applying the default node chain, exactly once.
    /// </remarks>
    internal static IObservable<MeshNode> WithCompilationInProgressOverlay(
        MeshNode node,
        string nodeType,
        MeshNode typeNode,
        IMessageHub meshHub,
        ILogger? logger)
    {
        // 🚨 NAME THE STATE, not just the fact. This line used to carry only the type version, so an
        // operator reading it could not tell a compile that is WORKING from one that will never
        // terminate — the two look identical here, and the distinguishing fields were only in a
        // different logger's COMPILE-TRACE lines, leaving whoever is debugging to correlate two
        // sources by timestamp (Plugins#1279, where a type sat behind this overlay for 48s with no
        // status transition and no compile error logged anywhere).
        //
        // `Status` says which phase it is stuck in — a null status means NOTHING has dispatched the
        // build at all (the first-build kickoff never ran), which is a different defect from
        // Compiling-forever. `HubConfig` says whether the type is truly static, which is the other
        // way a type reaches here without a compile to wait for.
        var inFlightDefinition = typeNode.Content as NodeTypeDefinition;
        logger?.LogInformation(
            "EnrichWithNodeType: compile for '{NodeType}' still in flight after {Grace:0}s — "
            + "activating compilation-in-progress overlay for '{InstancePath}' "
            + "(type version {Version}, Status={Status}, HubConfig={HasHubConfig}, "
            + "dispatched={Dispatched}, lastStarted={LastStarted})",
            nodeType, InFlightOverlayGrace.TotalSeconds, node.Path, typeNode.Version,
            inFlightDefinition?.CompilationStatus?.ToString() ?? "(null — nothing dispatched a build)",
            typeNode.HubConfiguration is not null,
            inFlightDefinition?.DispatchedBuildInputs ?? "(unstamped)",
            inFlightDefinition?.LastCompileStartedAt?.ToString("O") ?? "(never)");

        var overlay = CreateCompilationInProgressConfiguration(nodeType, node.Path);
        var nack = new UnhandledMessageNack(
            $"NodeType '{nodeType}' is compiling — '{node.Path}' activates when the build settles.",
            ErrorType.CompilationInProgress,
            nodeType);
        Func<MessageHubConfiguration, MessageHubConfiguration> composed =
            config => overlay(config).Set(nack);
        return Observable.Return(WithOverlaySelfHeal(
            node with { HubConfiguration = composed },
            meshHub, nodeType, typeVersionAtOverlay: typeNode.Version, logger));
    }

    /// <summary>
    /// The overlay's layout: the compile-progress page on the instance's <c>Overview</c> AND on
    /// every area the hub does not otherwise own.
    ///
    /// <para>🚨 The catch-all is the whole point. Registering only <c>Overview</c> did not remove
    /// the silent park — it MOVED it: every other area of an overlaid instance fell to
    /// <c>LayoutDefinition.BuildNotFoundControl</c> and told the user
    /// <c>"No renderer is registered for area `KeyMetrics`"</c>, i.e. a terminal "this area does
    /// not exist" for a state that resolves itself in seconds (#1411). Anyone deep-linking an
    /// area during a framework-bump sweep got that answer.</para>
    ///
    /// <para>Two details of the sanctioned catch-all shape (<c>KernelContainer</c>) are
    /// load-bearing here:</para>
    /// <list type="bullet">
    ///   <item><c>HasNamedRenderer</c> is evaluated against the definition that ALREADY carries
    ///     the <c>Overview</c> view — every renderer matching an area first disposes and REMOVES
    ///     that area's content, so two renderers for one area are last-wins-destructive (the
    ///     2026-07-03 eternal-spinner RCA). The named areas the mesh default config registers
    ///     (Data, Schema, Search, …) keep serving their generic views for the same reason.</item>
    ///   <item><c>StartWith(null)</c> — <c>LayoutDefinition.Render</c> composes an area's
    ///     renderers SEQUENTIALLY, so a catch-all that stays silent until the cross-hub type
    ///     stream emits would dam the node menu behind it. A null renders as a pass-through.</item>
    /// </list>
    ///
    /// <para>The redirect target is the area the caller ASKED for, not the instance root: once
    /// the build settles, a deep link to <c>…/KeyMetrics</c> must land back on
    /// <c>…/KeyMetrics</c>, not bounce the user to the overview of a page they never requested.</para>
    /// </summary>
    internal static Func<MessageHubConfiguration, MessageHubConfiguration>
        CreateCompilationInProgressConfiguration(string nodeType, string instancePath)
        => config => config.AddLayout(layout =>
        {
            var withOverview = layout.WithNodePage(MeshNodeLayoutAreas.OverviewArea,
                (host, _) => Progress(host, $"/{instancePath}"), EmergencyPageProvenance);
            return withOverview.WithView(
                ctx => !withOverview.HasNamedRenderer(ctx.Area),
                (host, ctx) => Progress(host, RedirectTarget(ctx.Area))
                    .StartWithInline((UiControl?)null));

            string RedirectTarget(string? area) => string.IsNullOrEmpty(area)
                ? $"/{instancePath}"
                : $"/{instancePath}/{area}";

            IObservable<UiControl?> Progress(LayoutAreaHost host, string redirectOnOk) =>
                NodeTypeLayoutAreas.CompileProgressView(
                    host,
                    // Cross-hub: the instance overlay observes the TYPE's node through the
                    // shared IMeshNodeStreamCache handle — same stream the enrichment waited on.
                    host.Hub.GetMeshNodeStream(nodeType),
                    nodeTypePath: nodeType,
                    redirectOnOk: redirectOnOk);
        });

    // Default guidance for a genuine Roslyn failure (Status=Error with captured
    // diagnostics). Other overlay callers (e.g. the framework-stale recompile
    // prompt) pass their own actionable guidance instead.
    private const string DefaultCompilationErrorGuidance =
        "Fix the source code or the NodeType's `sources` list, then use the **Recycle** menu to flush the cached grain (or call `GetDiagnostics` via MCP to re-check).";

    // Overlay copy for the UNSETTLED-build case (the slow-path timeout in
    // BuildEnrichmentChain). The genuine-error page's "There was a compilation
    // error… Please correct the code" is WRONG there — nothing is broken, the
    // build just hasn't settled yet (mesh restart in progress, recompile
    // storm-queued, per-NodeType hub unreachable). Keeps the ⚠ headline and a
    // "compilation" token — the overlay contract CompileErrorOverviewTest
    // asserts — while telling the operator the page self-recovers (the
    // WithOverlaySelfHeal watcher) with manual Recycle only as fallback.
    private const string UnsettledBuildIntro =
        "This item's type has not finished **compilation** yet, so its page couldn't be built.";
    /// <summary>
    /// Shared lead-in for EVERY overlay whose cause is an availability problem — a
    /// lookup timeout, a settle timeout, an assembly the store can't hand over. The
    /// one sentence that has to be there: this is not the author's code.
    /// </summary>
    private const string NoCodeChangeNeeded =
        "**No code change is needed for this.** ";
    // 🚨 The promise in this paragraph is a CLAIM the platform has to keep. It did not, for
    // 1 h 24 m of every course cover on memex (2026-08-17, issue #1814 defect B): the self-heal
    // watched a push stream that had gone permanently silent, so nothing re-checked and the card
    // outlived its cause until twelve roots were recycled by hand. ArmOverlaySelfHeal's
    // re-evaluation ladder is what makes the sentence true — don't weaken either without the other.
    private const string UnsettledBuildGuidance =
        "This usually happens while a mesh restart or a bulk recompile is still in progress. "
        + "The page recovers automatically: this instance re-checks the type's build (within a "
        + "minute at first, then less often) and recycles itself onto the real page as soon as the "
        + "build settles. If you don't want to wait, use the **Recycle** menu to refresh it now.";

    // Overlay copy for a REGISTRATION LOOKUP that never answered (the probe timeout).
    // Nothing about the type's source was read, so a "correct the code" page is a
    // straight falsehood.
    private const string LookupUnavailableIntro =
        "This item's type could not be looked up in time, so its page couldn't be built. "
        + "This is a lookup timeout — not a **compilation** error.";
    private const string LookupUnavailableGuidance =
        "The mesh did not answer the type-registration lookup within its budget — typically a "
        + "restart in progress, a slow storage backend, or a busy mesh hub. The page recovers "
        + "automatically once the lookup succeeds; use the **Recycle** menu to retry immediately.";

    // Overlay copy for "the build exists but its ASSEMBLY cannot be handed over here"
    // (pinned release unresolved, bytes missing from the store on this pod).
    private const string AssemblyUnavailableIntro =
        "This item's type has a build, but its compiled assembly could not be loaded on this node, "
        + "so its page couldn't be built. This is not a **compilation** error in the source.";
    private const string AssemblyUnavailableGuidance =
        "The assembly store reachable from here does not hold the bytes this build points at — a "
        + "fresh pod, a cold cache, or a release whose artifact was removed. Click **Recompile** "
        + "(or call `compile` via MCP) to republish them; clearing the pinned release also resolves it.";

    // Overlay copy for a persisted CompilationStatus.Unavailable — a driver already
    // gave up determining the state (see NodeTypeContractHandler's settle timeout).
    private const string UndeterminedBuildIntro =
        "This item's type did not report its **compilation** state in time, so its page couldn't be built.";
    private const string UndeterminedBuildGuidance =
        "The last attempt to determine this type's build state timed out — a mesh restart, a queued "
        + "bulk recompile, or a busy per-type hub. Nothing is known to be wrong with the code. The "
        + "page recovers automatically once the build settles; **Recompile** forces a fresh attempt.";

    // Overlay copy for an enrichment chain that FAULTED outright (a hub unreachable,
    // a stream errored) — the build was never even consulted.
    private const string EnrichmentFaultedIntro =
        "This item's type could not be prepared, so its page couldn't be built. "
        + "This is a platform fault — not a **compilation** error in the source.";
    private const string EnrichmentFaultedGuidance =
        "Preparing this type for the instance failed before its build was consulted; the summary "
        + "above names the fault, and the full stack is in the platform log. The page recovers on "
        + "its own: this instance keeps re-checking the type and recycles itself once it resolves. "
        + "Use the **Recycle** menu to retry immediately.";

    private const string FrameworkStaleIntro =
        "This item's type was built by a previous MeshWeaver version, so the **compilation** output "
        + "this process needs can't be loaded.";
    private const string FrameworkStaleGuidance =
        "This type's compiled assembly targets an older MeshWeaver build, so the current process "
        + "can't load it. Click **Recompile** (or call `compile` via MCP) to rebuild it against the "
        + "current framework — no source changes are needed.";

    /// <summary>
    /// Default label of the compile-log anchor. The rendered overlay localizes it
    /// through <c>host.Localize("ui.viewCompileLog")</c> at render time; this literal
    /// is the fallback for the pure builder (and its unit tests).
    /// </summary>
    internal const string ViewCompileLogLabel = "View full compile log →";

    /// <summary>
    /// WHY an instance is showing the emergency page — and therefore whether that page
    /// may tell the author to change code.
    ///
    /// <para>🚨 This exists because the answer used to be implicit: every overlay call
    /// site that passed no <c>guidance</c> silently inherited "There was a
    /// <b>compilation error</b>… <b>Please correct the code.</b>", so a 3 s registration
    /// lookup timeout, a 60 s settle timeout, an assembly the store couldn't hand over,
    /// and an ABI-stale DLL all told the author to fix source that Roslyn had never
    /// rejected (#641). Naming the cause makes the wording a DECISION, and
    /// <see cref="ImpliesCodeFix"/> pins which causes may make it.</para>
    /// </summary>
    internal enum OverlayCause
    {
        /// <summary>Roslyn rejected the source. A code fix IS the remedy.</summary>
        CompileFailed,

        /// <summary>Nothing is registered at the NodeType path — an authoring mistake.</summary>
        TypeNotRegistered,

        /// <summary>The registration lookup timed out: registration is UNKNOWN, not absent.</summary>
        LookupTimedOut,

        /// <summary>The type's build did not settle within its budget.</summary>
        BuildNotSettled,

        /// <summary>A driver recorded <see cref="CompilationStatus.Unavailable"/> — state undetermined.</summary>
        StateUndetermined,

        /// <summary>A build exists, but its assembly could not be resolved on this node.</summary>
        AssemblyUnavailable,

        /// <summary>The assembly was built against a previous framework version.</summary>
        FrameworkStale,

        /// <summary>The enrichment chain itself faulted before any build was consulted.</summary>
        EnrichmentFaulted
    }

    /// <summary>
    /// The single mapping from <see cref="OverlayCause"/> to the overlay's reason line,
    /// lead-in and guidance. <c>null</c> keeps the genuine-error wording byte-for-byte.
    /// </summary>
    internal static (string? Intro, string? CallToAction, string? Guidance) OverlayCopy(OverlayCause cause)
        => cause switch
        {
            OverlayCause.LookupTimedOut =>
                (LookupUnavailableIntro, NoCodeChangeNeeded, LookupUnavailableGuidance),
            OverlayCause.BuildNotSettled =>
                (UnsettledBuildIntro, NoCodeChangeNeeded, UnsettledBuildGuidance),
            OverlayCause.StateUndetermined =>
                (UndeterminedBuildIntro, NoCodeChangeNeeded, UndeterminedBuildGuidance),
            OverlayCause.AssemblyUnavailable =>
                (AssemblyUnavailableIntro, NoCodeChangeNeeded, AssemblyUnavailableGuidance),
            OverlayCause.EnrichmentFaulted =>
                (EnrichmentFaultedIntro, NoCodeChangeNeeded, EnrichmentFaultedGuidance),
            // The assembly is ABI-stale, not wrong: the guidance already said "no source
            // changes are needed" while the lead-in said "Please correct the code."
            // Contradictory copy is how an operator ends up editing working source.
            OverlayCause.FrameworkStale =>
                (FrameworkStaleIntro, NoCodeChangeNeeded, FrameworkStaleGuidance),
            // CompileFailed / TypeNotRegistered — a code or registration fix IS the
            // remedy, so the genuine-error wording stands.
            _ => (null, null, null)
        };

    /// <summary>
    /// True only for the causes whose remedy really is an edit by the author. Every other
    /// cause is an availability problem the page must present as "retry / wait".
    /// </summary>
    internal static bool ImpliesCodeFix(OverlayCause cause)
        => cause is OverlayCause.CompileFailed or OverlayCause.TypeNotRegistered;

    private static Func<MessageHubConfiguration, MessageHubConfiguration>
        CreateCompilationErrorConfiguration(
            string errorMessage, string? guidance, string? intro = null,
            string? callToAction = null, string? activityPath = null,
            System.Collections.Immutable.ImmutableList<KeyedText>? errorText = null)
    {
        // The markdown is assembled at RENDER time, so the compile-log anchor can be
        // localized off the viewing user's AccessContext (host.Localize) rather than
        // baked in English at enrichment time.
        return config => config.AddLayout(layout =>
            layout.WithNodePage(MeshNodeLayoutAreas.OverviewArea, (host, ctx) =>
                Observable.Return<UiControl?>(
                    // #7355 — a keyed platform refusal renders in the viewer's language.
                    BuildCompilationErrorMarkdown(
                        KeyedTexts.Localize(errorMessage, errorText, host.ViewerLocale()) ?? errorMessage,
                        guidance, intro, callToAction,
                        activityPath, host.Localize("ui.viewCompileLog"))),
                EmergencyPageProvenance));
    }

    /// <summary>
    /// Why the compile-error / compile-in-progress overlays carry no provenance line (#4500).
    ///
    /// <para>These are not the node's page — they are what stands in its place while the page
    /// cannot be built. The node's own <c>Created</c>/<c>Updated</c> stamps describe the INSTANCE,
    /// and the thing that is broken is its TYPE; printing them above a compiler diagnostic answers
    /// a question nobody on this page is asking, and pushes the diagnostic down the screen. The
    /// emergency card is deliberately a narrow, centred card with nothing else on it.</para>
    /// </summary>
    private static readonly NodePageProvenance EmergencyPageProvenance = NodePageProvenance.Declined(
        "An emergency overlay stands in for a page that cannot be built: the node's own stamps "
        + "describe the instance while the broken thing is its TYPE, so they answer nothing a "
        + "reader of a compiler diagnostic is asking. The card is deliberately the only thing on "
        + "the page. The real provenance is one click away on the node's Data area, which every "
        + "viewer with Read can open.");

    /// <summary>
    /// Why the execution-refused overlay carries no provenance line (#4500) — same reasoning as
    /// <see cref="EmergencyPageProvenance"/>, with the refusal's own two fingerprints already on
    /// the card as the thing a reader is actually chasing.
    /// </summary>
    private static readonly NodePageProvenance ExecutionRefusedProvenance = NodePageProvenance.Declined(
        "The refusal card already names the two fingerprints that differ — the adopted build and "
        + "the live one — which is the provenance a reader of THIS page is chasing. The node's own "
        + "Created/Updated stamps describe the instance, not the build mismatch that refused it.");

    /// <summary>The emergency page's card chrome — shared by every overlay cause so the refusal page
    /// and the compile-error page cannot drift apart visually.</summary>
    internal const string CompilationErrorCardStyle =
        "max-width: 820px; margin: 1.5rem auto; padding: 24px 28px; "
        + "border: 1px solid var(--error, #d13438); border-left: 4px solid var(--error, #d13438); "
        + "border-radius: 8px; background: var(--neutral-layer-2);";

    /// <summary>
    /// The refusal page's markdown, with EVERY user-visible string taken from
    /// <paramref name="localize"/> — a <c>Func</c> rather than a <c>LayoutAreaHost</c> so the
    /// wording is assertable with an echo localizer and no hub, circuit or rendered area
    /// (the <c>UserPreferencesLocalizationTest</c> pattern).
    ///
    /// <para>🚨 This is what stops <see cref="NodeTypeExecutionGate.RefusalSummary"/> — the English
    /// sentence built for the log line and the delivery NACK — from reaching a viewer. The three
    /// facts it needs travel as ARGUMENTS (the node path and the two fingerprints are a wire
    /// identifier and two opaque hashes, so they are verbatim in every language); the sentence
    /// around them comes from the catalog.</para>
    /// </summary>
    internal static string BuildExecutionRefusedMarkdown(
        Func<string, object?[], string> localize,
        string nodeType,
        (string Adopted, string Live) fingerprints,
        string? activityPath)
        => BuildCompilationErrorMarkdownText(
            errorMessage: localize(ExecutionRefusedSummaryKey,
                [nodeType, fingerprints.Adopted, fingerprints.Live]),
            guidance: localize(ExecutionRefusedGuidanceKey, []),
            intro: localize(ExecutionRefusedIntroKey, []),
            callToAction: localize(NoCodeChangeNeededKey, []),
            activityPath: activityPath,
            activityLinkLabel: localize("ui.viewCompileLog", []),
            heading: localize(PageUnavailableHeadingKey, []));

    private static UiControl BuildCompilationErrorMarkdown(
        string errorMessage, string? guidance, string? intro = null, string? callToAction = null,
        string? activityPath = null, string? activityLinkLabel = null)
        => Controls.Stack
            // Card-style emergency page: an error accent, a comfortable reading
            // width and generous padding so a broken instance gets a real
            // "here's what went wrong and how to fix it" PAGE — not a blank
            // spinner or a terse one-liner.
            .WithStyle(CompilationErrorCardStyle)
            .WithView(Controls.Markdown(
                BuildCompilationErrorMarkdownText(
                    errorMessage, guidance, intro, callToAction, activityPath, activityLinkLabel)));

    /// <summary>
    /// Builds the markdown body of the emergency compile-error page: a friendly
    /// headline, a one-line plain-language reason, the compiler diagnostics in a code
    /// block, and a clear "correct the code" call to action. Pure string builder so it
    /// can be unit-tested directly (<c>CompileErrorPageTest</c>). The <c>⚠</c> and
    /// <c>compilation</c> tokens are part of the overlay contract
    /// <c>CompileErrorOverviewTest</c> asserts — keep them.
    /// <para><paramref name="intro"/> / <paramref name="callToAction"/> override the
    /// genuine-error reason line and the "Please correct the code." lead-in for
    /// call sites where a code fix is NOT the remedy (every timeout / lookup-miss
    /// overlay). Null keeps the genuine-Error wording byte-for-byte.</para>
    /// <para><paramref name="activityPath"/> appends the "View full compile log →"
    /// anchor pointing at the NodeType's last compile activity — the same route the
    /// NodeType's own Overview offers, which the broken INSTANCE page previously
    /// lacked entirely.</para>
    /// <para><paramref name="heading"/> is the localized heading of the overlays whose copy comes
    /// from the catalog; null keeps the English one.</para>
    /// </summary>
    internal static string BuildCompilationErrorMarkdownText(
        string errorMessage, string? guidance, string? intro = null, string? callToAction = null,
        string? activityPath = null, string? activityLinkLabel = null, string? heading = null)
    {
        var newlineIdx = errorMessage.IndexOf('\n');
        var header = newlineIdx >= 0 ? errorMessage[..newlineIdx].TrimEnd(':') : errorMessage;
        var body = newlineIdx >= 0 ? errorMessage[(newlineIdx + 1)..].TrimEnd() : string.Empty;

        var sb = new System.Text.StringBuilder();
        sb.Append("# ⚠ ").Append(heading ?? "This page can't be displayed").Append("\n\n");
        sb.Append(intro ?? "There was a **compilation error** in this item's code, so its page couldn't be built.")
            .Append("\n\n");
        sb.Append("**").Append(header).Append("**\n");
        // Only emit the diagnostics code fence when there's actually a body to show.
        // A single-line message (the generic "Compilation failed" fallback or the
        // framework-stale prompt) would otherwise render an EMPTY ```text``` block —
        // the confusing artifact users reported.
        if (!string.IsNullOrEmpty(body))
            sb.Append("\n```text\n").Append(body).Append("\n```\n");
        sb.Append("\n---\n\n");
        sb.Append(callToAction ?? "**Please correct the code.** ")
            .Append(guidance ?? DefaultCompilationErrorGuidance).Append('\n');
        // The route to the diagnostics. A markdown link, never an embedded
        // LayoutAreaControl: the activity is history and may be unaddressable, and
        // subscribing to an inexistent address is the resubscribe storm.
        if (!string.IsNullOrEmpty(activityPath))
            sb.Append("\n[").Append(activityLinkLabel ?? ViewCompileLogLabel)
                .Append("](/").Append(activityPath).Append(")\n");
        return sb.ToString();
    }
}
