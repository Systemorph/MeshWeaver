using System.Collections.Concurrent;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Logging;

// 🚨 Namespace deliberately NOT MeshWeaver.Messaging.Serialization (where the file now lives).
// The type used to sit in MeshWeaver.Mesh.Contract, but MeshWeaver.Mesh.Contract REFERENCES
// MeshWeaver.Messaging.Hub — so the wire-level degrade seam (ObjectPolymorphicConverter) could not
// see it, which is exactly the hole this registry exists to plug. Moving the FILE down (it has zero
// mesh dependencies — Type, JsonElement, JsonSerializerOptions) while KEEPING the namespace means
// every existing `using MeshWeaver.Mesh.Services;` still resolves. That matters more than tidiness
// here: NodeType source stored in the mesh is compiled at RUNTIME and is invisible to `dotnet build`,
// so renaming a public namespace is a breaking change no build or test in this repo can catch.
namespace MeshWeaver.Mesh.Services;

/// <summary>
/// One content type becoming KNOWN to the mesh — the announcement
/// <see cref="IMeshContentTypeRegistry.Registrations"/> carries.
/// </summary>
/// <param name="ContentType">The CLR type that was just registered.</param>
/// <param name="NodeTypePath">The NodeType path it was registered under, when the registrar knew
/// one (the EXACT route — see <see cref="IMeshContentTypeRegistry.TryResolveByNodeType"/>).</param>
public sealed record MeshContentTypeRegistration(Type ContentType, string? NodeTypePath);

/// <summary>
/// Process-wide (mesh singleton) map from a dynamically-compiled NodeType's content
/// <c>$type</c> discriminator (its CLR short/full name) — and, where known, its NodeType
/// path — to the concrete CLR <see cref="Type"/>.
///
/// <para><b>Why this exists.</b> The <c>$type</c> → CLR-<see cref="Type"/> mapping for a
/// dynamically-compiled NodeType was registered ONLY as a per-hub side effect of
/// <c>MeshDataSource.WithContentType</c> (which runs at the per-node hub's cold
/// activation, into that hub's <c>JsonSerializerOptions</c>). System.Text.Json freezes each
/// hub's options on first use, and <c>PolymorphicTypeInfoResolver</c> deliberately refuses to
/// auto-adopt collectible-assembly (dynamic-node) types — so any hub whose options were frozen
/// without the registration (notably the domain-agnostic mesh-node cache hub) deserialises that
/// content to a bare <see cref="JsonElement"/>. After a GitSync re-import into a RUNNING process
/// the content re-materialises as <see cref="JsonElement"/> and every <c>Content is T</c> /
/// <c>as T</c> silently fails (pages render empty) until a manual recycle re-activates the hub.</para>
///
/// <para>This registry is the ONE mesh-wide source of truth for that mapping, independent of any
/// hub's frozen options: populated once (at <c>WithContentType</c>) and retained for the process
/// lifetime, it lets the degrade seams recover the concrete type on the ALREADY-degraded path — no
/// hot-path cost, no dependency on per-hub option ordering. Registered in DI exactly like
/// <c>IAssemblyStore</c> so it is reachable from every hub's <see cref="System.IServiceProvider"/>,
/// including the cache hub.</para>
///
/// <para><b>The three seams that consult it</b>, outermost first:
/// <list type="number">
/// <item><c>ObjectPolymorphicConverter.ReadObject</c> — the WIRE, and the broadest: EVERY hub that
/// receives such a node passes through it. It was the last one wired, which is why prod kept logging
/// <c>"Received '$type':'PluginContent' which is NOT registered in this (receiving) hub"</c> for every
/// plugin content type at once while the two seams below were already healing.</item>
/// <item><c>MeshNodeStreamCache</c> (GetStream + GetQuery) — the cache hub's read boundary.</item>
/// <item><c>MeshNodeStreamHandle.EnsureTypedContent</c> — the per-handle read boundary.</item>
/// </list>
/// None of them ADOPT the type into a hub's <c>ITypeRegistry</c>: they deserialise to the concrete
/// type explicitly, so a per-compile collectible identity never becomes a hub's long-lived answer for
/// that discriminator (see <c>PolymorphicTypeInfoResolver.WarnCollectibleSerialization</c>).</para>
///
/// <para>🚨 <b>A discriminator is a package-local name, so the map answers only where that name is
/// mesh-wide unique.</b> Two packages may each define a <c>Currency</c>; when both have registered,
/// the name resolves to NEITHER (see <see cref="TryResolveByDiscriminator"/>) and the content stays
/// a <see cref="JsonElement"/> for any hub that has not registered the type itself. The exact route
/// — <see cref="TryResolveByNodeType"/>, keyed on the node's own NodeType path — is never ambiguous
/// and is the durable answer for a caller that has the node in hand.</para>
/// </summary>
public interface IMeshContentTypeRegistry
{
    /// <summary>
    /// Records <paramref name="contentType"/> under its short name and full name (both are valid
    /// <c>$type</c> discriminators), and — when supplied — under its <paramref name="nodeTypePath"/>.
    /// Idempotent, and last-writer-wins for a REBUILD of the same declaration (a recompiled NodeType
    /// mints a new CLR identity under the same assembly name).
    ///
    /// <para>🚨 A discriminator claimed by two DIFFERENT declarations becomes
    /// <b>ambiguous</b> and stops resolving by name — see
    /// <see cref="TryResolveByDiscriminator"/>.</para>
    /// </summary>
    void Register(Type contentType, string? nodeTypePath = null);

    /// <summary>
    /// 🚨 <b>Registration is an EVENT, not just a side effect</b> — one emission per
    /// <see cref="Register"/> call.
    ///
    /// <para><b>The defect this closes (Systemorph/MeshWeaver#2952).</b> Every degrade seam
    /// resolves a node's content ONCE, on the emission it is handed: it asks this registry, and
    /// when the answer is "unknown" it emits the content as an untyped <see cref="JsonElement"/>
    /// and moves on. For an in-mesh NodeType — <c>Source/*.cs</c> compiled by Roslyn at RUNTIME —
    /// "unknown" is a state that ENDS: the type becomes known the moment its compile registers it
    /// here, typically a few hundred milliseconds later. Nothing observed that, so a node whose
    /// content loaded on the losing side of that race stayed untyped for the life of the hub: it
    /// rendered empty, refused content edits, and every reactive wait on its typed shape timed
    /// out. Nothing about it was random — it was a race whose loser never recovered, which is
    /// exactly why re-running "fixed" it.</para>
    ///
    /// <para><b>Contract: delivered OFF the registering thread.</b> <see cref="Register"/> is
    /// called from inside a <c>MessageHubConfiguration</c> build
    /// (<c>MeshDataSource.WithContentType</c>, at a per-node hub's cold activation), so a
    /// subscriber that renders a view or reads another node must never run on that thread — it
    /// would re-enter the hub construction that is registering the type. Subscribers therefore see
    /// notifications on the task pool, the same way a storage change notification arrives.</para>
    ///
    /// <para>Announcement only: it carries no content and resolves nothing. A subscriber
    /// re-asks <see cref="TryRecoverForNodeType"/> (or its own conversion) and keeps the answer
    /// only when it is now typed — so the notification can never make a read WORSE than it already
    /// was. 🚨 But an unrelated registration is NOT free here: it is still delivered, off-thread, to
    /// every subscriber. A subscriber that waits on particular types uses
    /// <see cref="RegistrationsMatching"/>, which drops them before the hop (#5555).</para>
    /// </summary>
    IObservable<MeshContentTypeRegistration> Registrations { get; }

    /// <summary>
    /// <see cref="Registrations"/>, narrowed to the announcements <paramref name="couldMatter"/>
    /// accepts — in <see cref="MeshContentTypeRegistry"/> with the predicate evaluated ON THE
    /// REGISTERING THREAD, before the hop (see the last paragraph for other implementers), so a
    /// registration the subscriber provably cannot use costs one predicate call and nothing else.
    ///
    /// <para>🚨 <b>This is the member a long-lived waiter must use</b> (#5555). Filtering
    /// <see cref="Registrations"/> AFTER the hop makes every registration in the mesh — and every
    /// per-node hub activation of a runtime-compiled NodeType is one — cost a scheduled drain for
    /// EVERY armed waiter: armed waiters × activations of dispatch, almost all of it for types the
    /// waiter discards. A mass activation is exactly when both factors are large at once.</para>
    ///
    /// <para><paramref name="couldMatter"/> runs inside <see cref="Register"/>'s caller — a hub
    /// configuration build — and inside the registry's announcement gate, so it must be a pure,
    /// cheap test of the announcement (a string compare), never a read, a conversion, a call back
    /// into this registry or anything that can block. 🚨 The blast radius of getting that wrong is
    /// the whole mesh: the gate serialises every concurrent <see cref="Register"/>, so one blocking
    /// predicate stalls every per-node hub activation that registers a type. What it lets through
    /// is still delivered off the registering thread, exactly as <see cref="Registrations"/> is.</para>
    ///
    /// <para>The pre-hop evaluation is a property of <see cref="MeshContentTypeRegistry"/>, which
    /// overrides this member. The DEFAULT implementation exists only so other implementers keep
    /// compiling: it filters <see cref="Registrations"/> after its hop — functionally the same
    /// answers, but without the cost guarantee. An implementer that serves many waiters overrides
    /// it.</para>
    /// </summary>
    /// <param name="couldMatter">Pure predicate: could this announcement possibly matter to the
    /// subscriber? It must stay a superset of what could — a wrongly dropped registration is never
    /// re-delivered.</param>
    /// <returns>The accepted announcements, delivered on the task pool.</returns>
    IObservable<MeshContentTypeRegistration> RegistrationsMatching(
        Func<MeshContentTypeRegistration, bool> couldMatter)
        => Registrations.Where(couldMatter);

    /// <summary>
    /// Resolves a <c>$type</c> discriminator (short or full name) to its CLR type — and REFUSES
    /// (returns <c>false</c>) a discriminator two different declarations have claimed.
    ///
    /// <para>🚨 <b>Why refusing beats answering.</b> A dynamically-compiled content type's
    /// discriminator is its bare CLR name, and that name is unique only inside its own package:
    /// one customer node repo ships <c>Currency</c> four times (<c>Reinsurance/Currency</c>,
    /// <c>ClaimsDeepfield/Currency</c>, <c>UWDeepfield/Currency</c>, <c>Ifrs17/Currency</c>) and
    /// eleven further names twice or more. With last-writer-wins, "the" <c>Currency</c> was
    /// whichever package's NodeType had compiled most recently — so one package's content
    /// deserialised into ANOTHER package's CLR record, dropping every member that record does not
    /// declare and materialising defaults it does. Which package won changed run to run, because
    /// registration happens at each type's compile, so the SAME input produced different results
    /// (Systemorph/MeshWeaver#1299).</para>
    ///
    /// <para>An unresolvable name leaves the content a <see cref="JsonElement"/> — honest,
    /// deterministic, and recoverable by <c>ContentAs&lt;T&gt;</c> at a consumer that knows which
    /// type it wants. A wrong answer is silent and lossy. <see cref="TryResolveByNodeType"/> stays
    /// exact and is unaffected: a caller that knows the node's NodeType always gets the right
    /// type.</para>
    /// </summary>
    bool TryResolveByDiscriminator(string discriminator, out Type contentType);

    /// <summary>Resolves a NodeType path to its content CLR type, when one was registered.</summary>
    bool TryResolveByNodeType(string nodeTypePath, out Type contentType);

    /// <summary>
    /// Best-effort recovery of a degraded <see cref="JsonElement"/> whose <c>$type</c> names a
    /// registered content type: reads the discriminator, resolves the concrete CLR type and
    /// deserialises <paramref name="content"/> to it using <paramref name="options"/> (the concrete
    /// target is passed explicitly, so the caller hub's registry need not know the type). Returns
    /// <c>null</c> when the element carries no resolvable <c>$type</c> or deserialisation fails —
    /// leaving the caller to keep the existing untyped-JsonElement warning for the genuinely
    /// unresolvable case. An AMBIGUOUS discriminator (two declarations, see
    /// <see cref="TryResolveByDiscriminator"/>) is one of the unresolvable cases.
    /// </summary>
    object? TryRecover(JsonElement content, JsonSerializerOptions options);

    /// <summary>
    /// 🚨 <b>The EXACT recovery, and the one to prefer wherever the node is in hand.</b> Resolves
    /// the content type from <paramref name="nodeTypePath"/> — the node's own
    /// <c>MeshNode.NodeType</c> — and deserialises <paramref name="content"/> to it.
    ///
    /// <para>This asks a question that always has one right answer, where
    /// <see cref="TryRecover"/> asks one that often has none: a NodeType path is mesh-unique by
    /// construction, so two packages that both ship a <c>Currency</c> get their own entry and their
    /// own answer. A bare discriminator cannot distinguish them, which is why the name route has to
    /// REFUSE a contested name — and a refusal leaves the caller reading a default-valued record
    /// (11 content types in one customer repo are in exactly that state).</para>
    ///
    /// <para>Falls back to <see cref="TryRecover"/> when the path is absent or unregistered, so a
    /// node with no NodeType (or one whose type has not activated yet) is no worse off than before.
    /// Returns <c>null</c> when neither route resolves.</para>
    /// </summary>
    object? TryRecoverForNodeType(string? nodeTypePath, JsonElement content, JsonSerializerOptions options);

    /// <summary>
    /// Records that <paramref name="nodeTypePath"/> PUBLISHED a build newer than the one this
    /// registry holds for it (MeshWeaver#9604). From then on, content carrying a member the held
    /// type does not declare is read as one the NEWER build added, so it is kept as the JSON it is
    /// instead of being narrowed into the held record. Without this mark, a member the held type
    /// lacks is as likely one an older build had and the current one REMOVED, and the content is
    /// typed with a warning, as before. A no-op when the held type IS the published build
    /// (<paramref name="publishedAssemblyMvid"/> equals its module version id), when the published
    /// identity is unknown (null), or when nothing is held.
    /// </summary>
    /// <param name="nodeTypePath">The NodeType that published.</param>
    /// <param name="publishedAssemblyMvid">The published build's MVID ("N" format), or null when unknown;
    /// an unknown identity marks nothing, since it cannot be told apart from the held build.</param>
    void NoteNewerBuildPublished(string nodeTypePath, string? publishedAssemblyMvid) { }

    /// <summary>
    /// Records whether the SOURCE of <paramref name="nodeTypePath"/> has moved past the build this
    /// registry holds for it, before any newer build is published (MeshWeaver#9604). A member the
    /// held type lacks is then one the moved source may have ADDED, exactly as after
    /// <see cref="NoteNewerBuildPublished"/>, so content carrying it is kept whole. The mark is
    /// taken back when the record says the held build matches its source again. A no-op unless
    /// <paramref name="recordedAssemblyMvid"/>, the build the NodeType's record describes, IS the
    /// held type's: the record of another build says nothing about this one.
    /// </summary>
    /// <param name="nodeTypePath">The NodeType whose record was read.</param>
    /// <param name="recordedAssemblyMvid">The MVID ("N" format) of the build the record names.</param>
    /// <param name="ahead">true when the live source differs from the source of that build.</param>
    void NoteSourceAhead(string nodeTypePath, string? recordedAssemblyMvid, bool ahead) { }

    /// <summary>
    /// Holds every content type of the NodeTypes at or under <paramref name="rootPath"/> as
    /// superseded while a package update runs (MeshWeaver#9604). The installer writes a type's new
    /// source and then the instances, and requests the release only afterwards, so no build and no
    /// observed source change can be relied on yet when an instance write is typed: the writer of
    /// the update is the one party that already knows.
    /// </summary>
    /// <param name="rootPath">The root the package installs under.</param>
    /// <returns>The hold; dispose it when the update ends. Holds nest.</returns>
    IDisposable HoldForUpdate(string rootPath) => System.Reactive.Disposables.Disposable.Empty;

    /// <summary>
    /// Whether <paramref name="contentType"/> is behind its NodeType: a newer build is published
    /// (<see cref="NoteNewerBuildPublished"/>), its source has moved past it
    /// (<see cref="NoteSourceAhead"/>), or its package is being updated right now
    /// (<see cref="HoldForUpdate"/>). Only then may a member it does not declare be treated as a
    /// member a newer build ADDED.
    /// </summary>
    /// <param name="contentType">A registered content type.</param>
    /// <returns>true when a newer build of it is known or due.</returns>
    bool IsSuperseded(Type contentType) => false;

    /// <summary>
    /// 🚨 <b>Opens the boot registration window for the WIRE-LEVEL verdict (MeshWeaver#7318).</b>
    /// Until <see cref="SettleDeferredUnresolvedWarnings"/> runs, a deserializer that could not
    /// resolve a <c>$type</c> hands its "NOT registered in this (receiving) hub" warning to
    /// <see cref="DeferUnresolvedWarning"/> instead of writing it: during the window that sentence
    /// cannot be decided yet, because the dynamic NodeTypes' content types register on a replica
    /// only as the registration pass reaches them.
    ///
    /// <para>The read-seam verdict has been deferred the same way since Plugins#2799
    /// (<c>ContentDegradationRegistry.DeferWarningsUntilRegistrationSettles</c>); the converter
    /// beneath those seams was not, so every portal boot still wrote one such line per runtime-
    /// compiled content type a boot-time reader touched (measured on memex-cloud: ~90 per pod, one
    /// pod per roll, every one of them recovered minutes later).</para>
    ///
    /// <para>Default: no window — a registry that does not implement it keeps every warning at
    /// the read, exactly as before.</para>
    /// </summary>
    void DeferUnresolvedWarningsUntilSettled() { }

    /// <summary>
    /// While the window opened by <see cref="DeferUnresolvedWarningsUntilSettled"/> is open, keeps
    /// <paramref name="warnIfStillUnresolved"/> and answers <c>true</c>; the settle invokes it once,
    /// and only when <paramref name="discriminator"/> still does not resolve by name then. Answers
    /// <c>false</c> when no window is open, and the caller then warns at the read.
    /// </summary>
    /// <param name="discriminator">The unresolved <c>$type</c>.</param>
    /// <param name="warnIfStillUnresolved">Writes the caller's warning.</param>
    /// <returns><c>true</c> when the warning was deferred to the settle.</returns>
    bool DeferUnresolvedWarning(string discriminator, Action warnIfStillUnresolved) => false;

    /// <summary>
    /// Closes the window and writes every deferred warning whose discriminator STILL does not
    /// resolve — a deferred verdict is re-timed, never dropped. A second call writes nothing.
    /// </summary>
    /// <returns>How many deferred warnings were written.</returns>
    int SettleDeferredUnresolvedWarnings() => 0;

    /// <summary>
    /// 🚨 The same deferral OUTSIDE the boot window, for a process whose reads register a type on
    /// demand (Systemorph/MeshWeaver.Plugins#7536). There an unresolved <c>$type</c> is not a verdict
    /// at the instant a converter meets it: the converters of the hubs that carry the node, and the
    /// read seam's own first parse, all run BEFORE the seam registers the type and answers typed. So
    /// every such read wrote "NOT registered in this (receiving) hub … renders empty" about content
    /// its reader then received typed.
    ///
    /// <para>While held, <see cref="DeferUnresolvedWarning"/> keeps each warning for
    /// <paramref name="hold"/> and then writes it if the name STILL does not resolve. Nothing is
    /// dropped: a type nobody registers is warned once, <paramref name="hold"/> later. Disposing the
    /// result settles what is still held and returns to warning at the read.</para>
    ///
    /// <para>Default: nothing is held, so an implementer without it warns at the read as before.</para>
    /// </summary>
    /// <param name="hold">How long a read may take to register the type.</param>
    /// <param name="scheduler">Clock of the hold; the default is the shared timer scheduler.</param>
    /// <returns>Ends the hold and settles what it still keeps.</returns>
    IDisposable HoldUnresolvedWarnings(TimeSpan hold, IScheduler? scheduler = null)
        => System.Reactive.Disposables.Disposable.Empty;
}

/// <summary>
/// Default <see cref="IMeshContentTypeRegistry"/>: two lock-free concurrent maps
/// (discriminator → claim, NodeType path → type). No mutable static state; one instance per mesh,
/// held as a DI singleton for the process lifetime.
/// </summary>
/// <param name="logger">Names an ambiguous discriminator once, with both declarations — the only
/// place the collision is visible. It is a fact to know when a payload read WITHOUT its node stays
/// untyped, not an instruction to rename: a node's content resolves by its NodeType.</param>
public sealed class MeshContentTypeRegistry(ILogger<MeshContentTypeRegistry>? logger = null)
    : IMeshContentTypeRegistry
{
    /// <summary>
    /// One discriminator's claim: the CLR type, WHICH declaration claimed it, and whether a second,
    /// different declaration has since claimed the same name (making the name unusable).
    /// </summary>
    /// <param name="ContentType">The type the (first) declaration registered.</param>
    /// <param name="Declaration">The declaring identity — see <see cref="DeclarationOf"/>.</param>
    /// <param name="Ambiguous">Set once and never cleared: a later rebuild of either claimant must
    /// not "heal" a name that two packages genuinely share.</param>
    private sealed record DiscriminatorClaim(Type ContentType, string Declaration, bool Ambiguous);

    private readonly ConcurrentDictionary<string, DiscriminatorClaim> _byDiscriminator = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Type> _byNodeType = new(StringComparer.OrdinalIgnoreCase);

    // Instance subject — the registry is a mesh-scoped singleton, so its lifetime IS the mesh's
    // and no process-wide state leaks across meshes (NoStaticState.md).
    //
    // 🚨 NOT a Replay/BehaviorSubject. This is an EDGE ("a type just became known"), not a value: a
    // subscriber that wants the current state asks the maps, which are always readable. A
    // ReplaySubject would also latch a terminal — and this subject never gets one (a registry has
    // no completion), so latching one transient fault forever (#1369) is a hazard with no upside.
    //
    // 🚨 Subject.Synchronize because Register IS called concurrently: every per-node hub activation
    // that runs WithContentType publishes here, and a post-roll recompile storm activates many at
    // once on different threads. A bare Subject's OnNext is not safe under that, and the IObserver
    // grammar it would break is the one every downstream operator relies on. Rx's own gate, the
    // same choice ModuleDiscoveryService / MeshNodeStreamCache made for the same reason.
    private readonly ISubject<MeshContentTypeRegistration> _registrations =
        Subject.Synchronize(new Subject<MeshContentTypeRegistration>());

    /// <inheritdoc />
    /// <remarks>
    /// 🚨 <c>ObserveOn</c> is the CONTRACT, not tuning: <see cref="Register"/> runs inside a hub
    /// configuration build, and a subscriber re-typing a node emits onward into whatever is bound
    /// to that node (a layout area, a Blazor view). Handing that work to the registering thread
    /// would re-enter hub construction from inside itself. Per-subscription by design — each
    /// subscriber gets its own queue, so one slow consumer cannot stall another.
    ///
    /// <para>🚨 <b>On <see cref="PooledContinuationScheduler"/>, never on
    /// <see cref="TaskPoolScheduler.Default"/> (#5555).</b> Rx's task pool advertises
    /// <see cref="ISchedulerLongRunning"/>, and <c>ObserveOn</c> then gives EVERY subscription a
    /// dedicated OS thread on its first announcement, which parks in <c>Monitor.Wait</c> until the
    /// subscription is disposed and is woken by every later <see cref="Register"/>. A subscriber
    /// here is a degraded node stream waiting for its type — thousands on a large portal, each
    /// holding the wait for its whole life — so that was one parked thread per waiter and a
    /// mesh-wide thundering herd on every per-node hub activation. The pooled scheduler withholds
    /// the long-running capability, so a delivery is one task-pool work item per batch.</para>
    /// </remarks>
    public IObservable<MeshContentTypeRegistration> Registrations
        => _registrations.ObserveOn(PooledContinuationScheduler.Instance);

    /// <inheritdoc />
    public IObservable<MeshContentTypeRegistration> RegistrationsMatching(
        Func<MeshContentTypeRegistration, bool> couldMatter)
        => _registrations.Where(couldMatter).ObserveOn(PooledContinuationScheduler.Instance);

    // The wire-level boot registration window (#7318) — see DeferUnresolvedWarningsUntilSettled.
    // Read and written ONLY under _windowGate, so "defer this warning?" and "close the window and
    // take what was deferred" are one decision each: a warning lands on exactly one side.
    private readonly object _windowGate = new();
    private bool _unresolvedWarningsDeferred;
    private System.Collections.Immutable.ImmutableList<(string Discriminator, Action Warn)> _deferredUnresolvedWarnings =
        System.Collections.Immutable.ImmutableList<(string Discriminator, Action Warn)>.Empty;

    // '$type' is payload-controlled, and every hub's converter defers each name once, so the list
    // is capped: past the cap a warning is written at the read, as without a window — visible,
    // never a memory sink.
    private const int MaxDeferredUnresolvedWarnings = 10_000;

    /// <inheritdoc />
    public void DeferUnresolvedWarningsUntilSettled()
    {
        lock (_windowGate)
            _unresolvedWarningsDeferred = true;
    }

    /// <inheritdoc />
    public bool DeferUnresolvedWarning(string discriminator, Action warnIfStillUnresolved)
    {
        if (string.IsNullOrEmpty(discriminator) || warnIfStillUnresolved is null)
            return false;
        UnresolvedWarningHold? hold;
        lock (_windowGate)
        {
            if (_unresolvedWarningsDeferred)
            {
                if (_deferredUnresolvedWarnings.Count >= MaxDeferredUnresolvedWarnings)
                    return false;
                _deferredUnresolvedWarnings = _deferredUnresolvedWarnings.Add((discriminator, warnIfStillUnresolved));
                return true;
            }
            hold = _unresolvedWarningHold;
        }
        return hold?.TryKeep(discriminator, warnIfStillUnresolved) == true;
    }

    /// <inheritdoc />
    public IDisposable HoldUnresolvedWarnings(TimeSpan hold, IScheduler? scheduler = null)
    {
        var opened = new UnresolvedWarningHold(this, hold, scheduler ?? Scheduler.Default);
        lock (_windowGate)
            _unresolvedWarningHold = opened;
        return System.Reactive.Disposables.Disposable.Create(() =>
        {
            lock (_windowGate)
                if (ReferenceEquals(_unresolvedWarningHold, opened))
                    _unresolvedWarningHold = null;
            opened.Dispose();
        });
    }

    private UnresolvedWarningHold? _unresolvedWarningHold;

    /// <summary>
    /// The warnings kept by <see cref="HoldUnresolvedWarnings"/>. Each is taken out of the map by
    /// exactly one of its own timer and the dispose, so it is decided once.
    /// </summary>
    private sealed class UnresolvedWarningHold(MeshContentTypeRegistry registry, TimeSpan hold, IScheduler scheduler)
        : IDisposable
    {
        private readonly object gate = new();
        private readonly Dictionary<long, (string Discriminator, Action Warn, IDisposable Timer)> kept = new();
        private long next;
        private bool ended;

        public bool TryKeep(string discriminator, Action warn)
        {
            lock (gate)
            {
                if (ended || kept.Count >= MaxDeferredUnresolvedWarnings)
                    return false;
                var id = next++;
                var timer = new System.Reactive.Disposables.SingleAssignmentDisposable();
                kept[id] = (discriminator, warn, timer);
                timer.Disposable = Observable.Timer(hold, scheduler).Subscribe(_ => Decide(id));
                return true;
            }
        }

        private void Decide(long id)
        {
            (string Discriminator, Action Warn, IDisposable Timer) entry;
            lock (gate)
                if (!kept.Remove(id, out entry))
                    return;
            Write(entry.Discriminator, entry.Warn);
        }

        // Outside the gate: a warning is a logger call, never work to hold a lock across.
        private void Write(string discriminator, Action warn)
        {
            if (!registry.TryResolveByDiscriminator(discriminator, out Type _))
                warn();
        }

        public void Dispose()
        {
            (string Discriminator, Action Warn, IDisposable Timer)[] remaining;
            lock (gate)
            {
                if (ended)
                    return;
                ended = true;
                remaining = [.. kept.Values];
                kept.Clear();
            }
            foreach (var (discriminator, warn, timer) in remaining)
            {
                timer.Dispose();
                Write(discriminator, warn);
            }
        }
    }

    /// <inheritdoc />
    public int SettleDeferredUnresolvedWarnings()
    {
        System.Collections.Immutable.ImmutableList<(string Discriminator, Action Warn)> deferred;
        lock (_windowGate)
        {
            if (!_unresolvedWarningsDeferred)
                return 0;
            _unresolvedWarningsDeferred = false;
            deferred = _deferredUnresolvedWarnings;
            _deferredUnresolvedWarnings = System.Collections.Immutable.ImmutableList<(string Discriminator, Action Warn)>.Empty;
        }

        // Outside the gate: a warning is a logger call, never work to hold the window's lock across.
        var written = 0;
        foreach (var (discriminator, warn) in deferred)
        {
            if (TryResolveByDiscriminator(discriminator, out _))
                continue;
            warn();
            written++;
        }
        return written;
    }

    /// <summary>
    /// WHO declared a content type — the NodeType path when the caller knows it, otherwise the
    /// declaring assembly's simple name. For a runtime-compiled NodeType that assembly name is
    /// derived from the NodeType's own path (<c>NodeTypeRelease.GetSanitizedPath</c>), so it is
    /// stable across REBUILDS of one type and differs between two types that merely share a short
    /// name. That is exactly the distinction the ambiguity rule needs, and it needs no plumbing at
    /// the single <c>WithContentType</c> call site.
    /// </summary>
    private static string DeclarationOf(Type contentType, string? nodeTypePath) =>
        !string.IsNullOrEmpty(nodeTypePath)
            ? "nodeType:" + nodeTypePath
            : "assembly:" + (contentType.Assembly.GetName().Name ?? contentType.Assembly.FullName ?? "?");

    /// <inheritdoc />
    public void Register(Type contentType, string? nodeTypePath = null)
    {
        if (contentType is null)
            return;
        var declaration = DeclarationOf(contentType, nodeTypePath);
        var fullName = contentType.FullName is { } full && !string.Equals(full, contentType.Name, StringComparison.Ordinal)
            ? full
            : null;
        // 🚨 ONE critical section with Evict. Registration and eviction each touch several
        // entries, and they race: an unload that begins between the strong inserts and the
        // Unloading subscription would never evict them, and two interleaved evictions could leave
        // an older generation's shadow entry over a newer one's. Short, synchronous, no callbacks
        // inside — the announcement below stays outside it.
        lock (_gate)
        {
            // Subscribed BEFORE any strong claim is published. An unload that begins after this
            // line reaches Evict, which waits for this section and then sweeps the claims made
            // below; subscribed afterwards, a context's FIRST registration could lose the one-shot
            // event between its inserts and the subscription.
            TrackCollectible(contentType);
            if (IsUnloading(contentType))
            {
                // A LATE registration: this generation's Unloading already fired and will not fire
                // again, so a strong entry would be a permanent root of a generation on its way
                // out. It goes straight to the weak shadow — resolvable while alive, never
                // displacing a successor that already holds the strong claim.
                Demote(contentType.Name, contentType);
                if (fullName is not null)
                    Demote(fullName, contentType);
                if (!string.IsNullOrEmpty(nodeTypePath) && !_byNodeType.ContainsKey(nodeTypePath))
                    _demotedByNodeType[nodeTypePath] = new WeakReference<Type>(contentType);
            }
            else
            {
                ClaimDiscriminator(contentType.Name, contentType, declaration);
                if (fullName is not null)
                    ClaimDiscriminator(fullName, contentType, declaration);
                if (!string.IsNullOrEmpty(nodeTypePath))
                {
                    _byNodeType[nodeTypePath] = contentType;
                    // The successor holds the claim now; the superseded generation's shadow entry is done.
                    _demotedByNodeType.TryRemove(nodeTypePath, out _);
                }
            }
        }

        // 🚨 ANNOUNCE LAST — after BOTH maps carry the entry. A subscriber's first act is to
        // re-ask this registry, so publishing earlier would hand it the very "unknown" answer the
        // notification exists to retract, and the retry would be spent on nothing.
        _registrations.OnNext(new MeshContentTypeRegistration(contentType, nodeTypePath));
    }

    // Collectible load contexts this registry holds types from, so it subscribes to each one's
    // Unloading exactly once. A ConditionalWeakTable, never a dictionary keyed by the context — that
    // would root the very generation it must let go of.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<System.Runtime.Loader.AssemblyLoadContext, object> _tracked = new();
    private static readonly object Tracked = new();

    /// <summary>
    /// 🚨 A type from a COLLECTIBLE context (a runtime-compiled NodeType build, a module generation
    /// held in its own context) must leave these maps when its context unloads. A replaced build is
    /// normally overwritten by its successor's registration, but a type nothing re-registers — a
    /// module swapped live whose hubs have not re-activated yet — stayed here for the life of the
    /// process, and this map was then the ONLY strong root of the swapped-out generation (measured:
    /// a heap dump of a retained MeshWeaver.AI generation after a live swap). Evicting on
    /// <c>Unloading</c> removes only entries whose type belongs to the unloading context, so a
    /// successor that already registered keeps its claim.
    ///
    /// <para>🚨 <b>Leaving the STRONG maps is not the same as becoming unresolvable
    /// (Systemorph/MeshWeaver.Plugins#2799).</b> <c>AssemblyLoadContext.Unload()</c> is cooperative:
    /// <c>Unloading</c> fires when the unload is INITIATED — a hub torn down, a context superseded
    /// — while the generation is still fully loaded and its typed objects are still held by the
    /// node-stream cache and by live hubs. Dropping the entries outright at that instant made a
    /// perfectly loaded type untypeable for every later read until some successor registered — and
    /// on a replica where none ever does (an outgoing pod during a roll: its hubs are leaving, and
    /// a build the next generation published is not one it adopts) that was for the rest of the
    /// process's life. Measured on an outgoing memex-cloud pod, 2026-10-10: fifteen reads of
    /// <c>Ops/Status/*</c> degraded to untyped content in the 80 s before the host stopped, for a
    /// type that pod had typed for 45 minutes. The old build must keep working until a newer one
    /// is bound.</para>
    ///
    /// <para>So an evicted entry is DEMOTED to a weak shadow — the same shape, for the same reason,
    /// as <c>TypeRegistry</c>'s (MeshWeaver#1169): it keeps answering for exactly as long as
    /// something else keeps the generation alive, roots nothing, and is displaced by the first
    /// successor registration. Once the generation is collected the weak entry is dead and the
    /// lookup answers "unknown", exactly as full eviction did.</para>
    /// </summary>
    private void TrackCollectible(Type contentType)
    {
        if (!contentType.Assembly.IsCollectible
            || System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(contentType.Assembly) is not { IsCollectible: true } context
            || _tracked.TryGetValue(context, out _))
            return;
        _tracked.AddOrUpdate(context, Tracked);
        context.Unloading += Evict;
    }

    // The weak shadow: entries demoted from the strong maps when their generation BEGAN unloading.
    // WeakReference only — nothing here roots a generation. See TrackCollectible.
    private readonly ConcurrentDictionary<string, WeakReference<Type>> _demotedByDiscriminator = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, WeakReference<Type>> _demotedByNodeType = new(StringComparer.OrdinalIgnoreCase);

    private readonly object _gate = new();

    // Contexts whose Unloading has already fired, so a registration that arrives afterwards is
    // never given a strong entry. LONG weak references in an immutable list, deliberately not a
    // ConditionalWeakTable: Evict can run on the finalizer thread after this registry became
    // unreachable, and a table's own container may be finalized by then (a NullReferenceException
    // out of GC.RunFinalizers ends the process). A long weak reference survives its target's
    // finalization, which is exactly the state a finalizer-initiated unload is in.
    private System.Collections.Immutable.ImmutableList<WeakReference<System.Runtime.Loader.AssemblyLoadContext>> _unloading =
        System.Collections.Immutable.ImmutableList<WeakReference<System.Runtime.Loader.AssemblyLoadContext>>.Empty;

    /// <summary>Whether <paramref name="contentType"/>'s collectible context has begun unloading.
    /// Called under <see cref="_gate"/>, on a live registry; prunes markers of collected contexts.</summary>
    private bool IsUnloading(Type contentType)
    {
        if (_unloading.IsEmpty || !contentType.Assembly.IsCollectible)
            return false;
        var context = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(contentType.Assembly);
        var found = false;
        var live = _unloading;
        foreach (var marker in _unloading)
            if (!marker.TryGetTarget(out var unloading))
                live = live.Remove(marker);
            else if (ReferenceEquals(unloading, context))
                found = true;
        _unloading = live;
        return found;
    }

    // 🚨 This runs on whatever thread initiates the unload — including the FINALIZER thread, when a
    // context nobody unloaded explicitly is finalized (AssemblyLoadContext.Finalize → InitiateUnload).
    // An exception there ends the process, and this registry may itself be unreachable by then, so
    // it reads nothing finalizable: a plain lock, the concurrent maps, an immutable list, and
    // weak references it CREATES (never ones it reads).
    private void Evict(System.Runtime.Loader.AssemblyLoadContext unloading)
    {
        lock (_gate)
        {
            // Marked FIRST and inside the section, so no registration from this generation can land
            // a strong entry after the sweep below.
            _unloading = _unloading.Add(
                new WeakReference<System.Runtime.Loader.AssemblyLoadContext>(unloading, trackResurrection: true));
            foreach (var entry in _byDiscriminator)
                if (ReferenceEquals(System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(entry.Value.ContentType.Assembly), unloading)
                    && _byDiscriminator.TryRemove(entry)
                    // A contested name stays unresolvable: the shadow must not hand out the answer
                    // the strong map was deliberately refusing.
                    && !entry.Value.Ambiguous)
                    Demote(entry.Key, entry.Value.ContentType);
            foreach (var entry in _byNodeType)
                if (ReferenceEquals(System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(entry.Value.Assembly), unloading)
                    && _byNodeType.TryRemove(entry))
                    _demotedByNodeType[entry.Key] = new WeakReference<Type>(entry.Value);
        }
    }

    private void Demote(string discriminator, Type contentType)
    {
        if (!_byDiscriminator.ContainsKey(discriminator))
            _demotedByDiscriminator[discriminator] = new WeakReference<Type>(contentType);
    }

    /// <summary>The demoted type under <paramref name="key"/> while its generation is still alive;
    /// a dead entry is pruned (pair-exact, so a fresh demotion under the same key survives).
    /// <para>A hit hands out a strong reference, so a demoted type that keeps being READ stays
    /// loaded until a successor registers — the intended reading of "the old build keeps working".
    /// It is bounded at one superseded generation per name: the next registration displaces it.</para></summary>
    private static bool TryResolveDemoted(
        ConcurrentDictionary<string, WeakReference<Type>> shadow, string key, out Type contentType)
    {
        if (shadow.TryGetValue(key, out var weak))
        {
            if (weak.TryGetTarget(out var alive))
            {
                contentType = alive;
                return true;
            }
            shadow.TryRemove(new KeyValuePair<string, WeakReference<Type>>(key, weak));
        }
        contentType = null!;
        return false;
    }

    private void ClaimDiscriminator(string discriminator, Type contentType, string declaration)
    {
        var claim = _byDiscriminator.AddOrUpdate(
            discriminator,
            _ => new DiscriminatorClaim(contentType, declaration, Ambiguous: false),
            (_, previous) => previous.Ambiguous
                // Already contested — keep it contested. A rebuild of one claimant does not make
                // the name unique again.
                ? previous
                // The SAME CLR type registered again — two NodeTypes sharing one compiled record
                // (a package's shared Source folder). One type, one answer: never ambiguous.
                : ReferenceEquals(previous.ContentType, contentType)
                    ? previous
                    : string.Equals(previous.Declaration, declaration, StringComparison.Ordinal)
                        // Same declaration, new identity: a REBUILD. The newest one is the answer.
                        ? new DiscriminatorClaim(contentType, declaration, Ambiguous: false)
                        : previous with { Ambiguous = true });
        // Warn only for a genuinely CONTESTING registration. A rebuild of a claimant that is
        // already contested re-enters here with a new CLR identity but the SAME declaration, and
        // warning on that would print "two different declarations (X and X)" — a misleading line
        // about a name whose collision was already reported (Copilot review).
        if (claim.Ambiguous && !string.Equals(claim.Declaration, declaration, StringComparison.Ordinal))
            WarnAmbiguous(discriminator, claim.Declaration, declaration);
        // A strong claim stands for this name now; the superseded generation's shadow entry is done.
        _demotedByDiscriminator.TryRemove(discriminator, out _);
    }

    // Once per (discriminator, second declaration): the collision is a permanent property of the
    // installed content, so repeating it on every recompile would be noise — but staying silent
    // would make "renders empty" unexplainable, since the refusal to resolve is deliberate.
    private readonly ConcurrentDictionary<string, byte> _warned = new(StringComparer.Ordinal);

    private void WarnAmbiguous(string discriminator, string first, string second)
    {
        if (logger is null || !_warned.TryAdd(discriminator + "|" + second, 0))
            return;
        logger.LogWarning(
            "Content type discriminator '{Discriminator}' is claimed by two different declarations "
            + "({First} and {Second}) — it is no longer resolved by NAME, because answering with one of "
            + "the two would deserialise one package's content into the other's record. This is no fault "
            + "by itself: a mesh node's content is typed by the node's own NodeType, which is unique, so "
            + "both packages keep working and nothing has to be renamed. Only a payload read without its "
            + "node (a message, a nested value) stays an untyped JsonElement on a hub that has not "
            + "registered the type itself; read it with ContentAs<T>.",
            discriminator, first, second);
    }

    /// <inheritdoc />
    public bool TryResolveByDiscriminator(string discriminator, out Type contentType)
    {
        if (string.IsNullOrEmpty(discriminator))
        {
            contentType = null!;
            return false;
        }
        if (_byDiscriminator.TryGetValue(discriminator, out var claim))
        {
            // A strong claim decides alone — a contested one is refused, never answered from the shadow.
            contentType = claim.Ambiguous ? null! : claim.ContentType;
            return !claim.Ambiguous;
        }
        return TryResolveDemoted(_demotedByDiscriminator, discriminator, out contentType);
    }

    /// <inheritdoc />
    public bool TryResolveByNodeType(string nodeTypePath, out Type contentType)
    {
        if (string.IsNullOrEmpty(nodeTypePath))
        {
            contentType = null!;
            return false;
        }
        if (_byNodeType.TryGetValue(nodeTypePath, out var t))
        {
            contentType = t;
            return true;
        }
        return TryResolveDemoted(_demotedByNodeType, nodeTypePath, out contentType);
    }

    /// <inheritdoc />
    public object? TryRecover(JsonElement content, JsonSerializerOptions options)
    {
        if (content.ValueKind != JsonValueKind.Object
            || !content.TryGetProperty("$type", out var typeProp)
            || typeProp.ValueKind != JsonValueKind.String)
            return null;

        var discriminator = typeProp.GetString();
        if (discriminator is null || !TryResolveByDiscriminator(discriminator, out var contentType))
            return null;

        return Materialize(content, contentType, options);
    }

    /// <inheritdoc />
    public object? TryRecoverForNodeType(
        string? nodeTypePath, JsonElement content, JsonSerializerOptions options)
    {
        if (content.ValueKind != JsonValueKind.Object)
            return null;
        // Exact first: keyed on the node's own NodeType, so a name two packages share is not a
        // problem to be refused — each package's nodes resolve to their own type.
        //
        // 🚨 …but only when the content's OWN discriminator does not contradict it. Materialize
        // deserialises to whatever type it is handed, and System.Text.Json ignores members that
        // type does not declare and materialises defaults for the ones it does — so feeding it a
        // mismatched type SUCCEEDS and returns a plausible, wrong object. That is what turned one
        // bad registry entry into Systemorph/MeshWeaver#1379: an instance served its NodeType's
        // NodeTypeDefinition as its own content, silently, on every read. The entry that caused it
        // is fixed at the writer (MeshNodeHubFactory), but "the map said so" must never again be
        // enough on its own to reshape content — an unresolvable read is honest and recoverable,
        // a wrongly-typed one is neither.
        if (nodeTypePath is not null
            && TryResolveByNodeType(nodeTypePath, out var exact)
            && ContentDiscriminator.Admits(content, exact)
            && Materialize(content, exact, options) is { } recovered)
            return recovered;
        // Then the name route, for a node with no NodeType or a type not yet activated in this
        // process. It still refuses a contested name — that refusal is what keeps a wrong answer
        // from being silently lossy.
        return TryRecover(content, options);
    }

    // Held builds a NodeType has superseded with a published newer one (MeshWeaver#9604). Keyed by
    // the Type itself, weakly, so a superseded generation's collectible context can still unload.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Type, object> _superseded = new();

    /// <inheritdoc />
    public void NoteNewerBuildPublished(string nodeTypePath, string? publishedAssemblyMvid)
    {
        if (string.IsNullOrEmpty(nodeTypePath) || !TryResolveByNodeType(nodeTypePath, out var held))
            return;
        // Only a BUILD can be superseded by a newer build: a framework or module type the NodeType
        // merely names (not compiled from its Source/) is not what the publication replaced.
        if (!held.Assembly.IsCollectible)
            return;
        // The held type already IS the published build: nothing newer is known. An UNKNOWN published
        // identity proves nothing either: every compile and adoption stamps the MVID it publishes, so a
        // null one is a legacy record, and the held build may already be that very publication
        // (another hub of the type recycled onto it first). A wrong mark would keep content untyped
        // until a restart, so it fails toward the pre-#9604 typed-with-a-warning behaviour instead.
        if (string.IsNullOrEmpty(publishedAssemblyMvid)
            || string.Equals(MvidOf(held), publishedAssemblyMvid, StringComparison.OrdinalIgnoreCase))
            return;
        _superseded.AddOrUpdate(held, Tracked);
    }

    // Held builds whose NodeType's source has moved on, with nothing newer published yet. Separate
    // from _superseded because this mark can be taken back; a publication cannot. Weak keys, as above.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Type, object> _sourceAhead = new();

    /// <inheritdoc />
    public void NoteSourceAhead(string nodeTypePath, string? recordedAssemblyMvid, bool ahead)
    {
        if (string.IsNullOrEmpty(nodeTypePath)
            || string.IsNullOrEmpty(recordedAssemblyMvid)
            || !TryResolveByNodeType(nodeTypePath, out var held)
            || !held.Assembly.IsCollectible
            || !string.Equals(MvidOf(held), recordedAssemblyMvid, StringComparison.OrdinalIgnoreCase))
            return;
        if (ahead)
            _sourceAhead.AddOrUpdate(held, Tracked);
        else
            _sourceAhead.Remove(held);
    }

    // Roots of the package updates in flight, with a count because holds nest. Matched by NodeType
    // PATH at the moment of the question, never resolved to types when the hold opens: a type that
    // registers during the update must be covered too.
    private readonly ConcurrentDictionary<string, int> _updating = new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public IDisposable HoldForUpdate(string rootPath)
    {
        if (string.IsNullOrEmpty(rootPath))
            return System.Reactive.Disposables.Disposable.Empty;
        lock (_updating)
            _updating[rootPath] = _updating.GetValueOrDefault(rootPath) + 1;
        return System.Reactive.Disposables.Disposable.Create(() =>
        {
            lock (_updating)
            {
                if (_updating.GetValueOrDefault(rootPath) is > 1 and var count)
                    _updating[rootPath] = count - 1;
                else
                    _updating.TryRemove(rootPath, out _);
            }
        });
    }

    private bool IsBeingUpdated(Type contentType)
    {
        if (_updating.IsEmpty || !contentType.Assembly.IsCollectible)
            return false;
        var roots = _updating.Keys;
        return _byNodeType.Any(e => ReferenceEquals(e.Value, contentType) && UnderAny(e.Key))
            || _demotedByNodeType.Any(e =>
                e.Value.TryGetTarget(out var alive) && ReferenceEquals(alive, contentType) && UnderAny(e.Key));

        bool UnderAny(string path) => roots.Any(root =>
            path.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            && (path.Length == root.Length || path[root.Length] == '/'));
    }

    private static string? MvidOf(Type type)
    {
        try
        {
            return type.Assembly.ManifestModule.ModuleVersionId.ToString("N");
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public bool IsSuperseded(Type contentType)
        => _superseded.TryGetValue(contentType, out _)
           || _sourceAhead.TryGetValue(contentType, out _)
           || IsBeingUpdated(contentType);

    private object? Materialize(JsonElement content, Type contentType, JsonSerializerOptions options)
    {
        // 🚨 The #9604 refusal is decided BEFORE binding, so it never depends on whether the bind
        // succeeds: a superseded type that cannot carry every member is refused (and named) here,
        // and a null from the bind below is therefore always a BINDING failure the caller reports.
        if (IsSuperseded(contentType) && IsLossy(content, contentType, options))
            return null;
        object? recovered;
        try
        {
            // Deserialise to the CONCRETE type explicitly: STJ maps the JSON to its properties and
            // ignores the stale $type member, so recovery works regardless of whether `options`'
            // (frozen) registry knows the type — exactly the ContentAs<T> JsonElement contract.
            recovered = options.UnmappedMemberHandling == JsonUnmappedMemberHandling.Disallow
                        && contentType.IsSealed
                ? MeshWeaver.Messaging.Serialization.JsonElementNormalizer
                    .DeserializeIgnoringDiscriminator(content, contentType, options)
                : content.Deserialize(contentType, options);
        }
        catch (Exception ex) when (
            MeshWeaver.Messaging.Serialization.JsonElementNormalizer.KeepsRawJson(ex, options)
            && ex is not ArgumentException)
        {
            return null;
        }

        // 🚨 OUTSIDE the try, deliberately: a DIAGNOSTIC must never be able to change the answer.
        // Called inside it, any throw while composing the report — EnumerateObject on content that
        // is a primitive or an array, say — would be swallowed by the catch above and silently turn
        // a SUCCESSFUL recovery into null. That is the very failure mode this report exists to
        // expose, so it must not be reachable through the report itself (Copilot review, #1388).
        // 🚨 A recovery that would DROP authored members is REFUSED — but only while a NEWER build
        // of the held type is known (MeshWeaver#9604): the content stays the JSON it is, every
        // member intact, and the registration of that newer build types it. Answering with the
        // narrowed object then was a silent loss on every read and a permanent one on every write
        // that followed it. With no newer build known, a member the type lacks is as likely one the
        // current build REMOVED, and refusing would leave that content untyped forever — so it is
        // typed, with a warning naming what it drops, as before.
        if (recovered is not null && IsLossy(content, contentType, options))
            return null;
        return recovered;
    }

    // Once per (target type, dropped member set): a mismatch is a property of the installed
    // content + declaration, so repeating it on every read would be noise.
    private readonly ConcurrentDictionary<string, byte> _warnedLossy = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether a recovery would drop members, naming them once. <b>STJ ignores what the target does not
    /// declare</b>, so materialising into a type that cannot represent the content SUCCEEDS and
    /// returns a plausible, wrong object — the loss leaves no exception and no trace, and a later
    /// persistence echo can make it permanent. Two of the three ways to get a wrong target are
    /// already refused outright (an ambiguous discriminator, and one that contradicts the NodeType
    /// declaration); the third — a declaration that simply names a type nothing instantiates —
    /// cannot be detected from types alone, so it is reported here instead.
    ///
    /// <para>REFUSED since MeshWeaver#9604 when a NEWER build of the type is known
    /// (<see cref="IsSuperseded"/>): the member is then one that build added — a package update adds
    /// a member and writes its data in the same release, while the mesh still holds the older build —
    /// and materialising into the older record dropped that data on every read and, through the
    /// write that followed, in storage. With no newer build known the member may be one the current
    /// build REMOVED, so the content is typed and the drop reported, as before. Refused content stays an element: <c>ContentAs&lt;T&gt;</c>
    /// still types it for a reader that names its own type, and a registration of a type that carries
    /// every member types it. A target with a <see cref="JsonExtensionDataAttribute"/> buffer loses
    /// nothing, so it is never refused.</para>
    ///
    /// <para>Systemorph/MeshWeaver#1388: three sample Article NodeTypes declared a content type
    /// that no instance used, and every article created without an explicit <c>$type</c> was
    /// reshaped into it — losing <c>abstract</c>, which that type had no member for, with nothing
    /// logged anywhere.</para>
    /// </summary>
    private bool IsLossy(JsonElement content, Type contentType, JsonSerializerOptions options)
    {
        // Only an object HAS members to drop; Undeclared answers empty for anything else, and for a
        // target with a [JsonExtensionData] buffer (which loses nothing).
        var dropped = ContentMemberCoverage.Undeclared(content, contentType, options);
        if (dropped.Count == 0)
            return false;

        var members = string.Join(", ", dropped);
        if (!IsSuperseded(contentType))
        {
            // No newer build is known: the extra members may be ones this build REMOVED. Type it
            // and say what it drops — the pre-#9604 behaviour (#1388), never a permanent refusal.
            if (logger is not null && _warnedLossy.TryAdd("typed|" + contentType.FullName + "|" + members, 0))
                logger.LogWarning(
                    "Content recovered into '{ContentType}' DROPS {Count} authored member(s) it does not "
                    + "declare: {Members}. No newer build of the type is known, so these are read as "
                    + "members a build removed; a write back through this record makes the loss "
                    + "permanent. If the NodeType declares a content type its instances do not use, "
                    + "declare the one they carry, or give '{ContentType}' a [JsonExtensionData] buffer.",
                    contentType.Name, dropped.Count, members, contentType.Name);
            return false;
        }

        if (logger is not null && _warnedLossy.TryAdd(contentType.FullName + "|" + members, 0))
            logger.LogWarning(
                "Content NOT recovered into '{ContentType}': it cannot carry {Count} authored member(s): "
                + "{Members}. System.Text.Json drops what the target does not declare, so the typed "
                + "object would silently lose those values, and a write back through it would make the "
                + "loss permanent (MeshWeaver#9604) — the content stays the JSON it is. Either the "
                + "registered build of '{ContentType}' predates the members (a newer build types it once "
                + "it registers), the NodeType declares a content type its instances do not use (declare "
                + "the one they carry), or '{ContentType}' needs a [JsonExtensionData] buffer to "
                + "round-trip them.",
                contentType.Name, dropped.Count, members, contentType.Name, contentType.Name);
        return true;
    }
}
