using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using MeshWeaver.Mesh.Services;

namespace MeshWeaver.Graph.Configuration;

/// <summary>
/// What THIS process stamped on a NodeType when it adopted prebuilt bytes for it — the record the
/// adoption WROTE, plus the node version it was written over.
/// </summary>
/// <param name="NodeTypePath">The NodeType's mesh path.</param>
/// <param name="ObservedVersion">The <see cref="MeshNode.Version"/> the adoption READ before its
/// own write. The write bumps the node, so any snapshot at or below this version provably PREDATES
/// the adoption, and any snapshot above it provably contains it (or something later still).</param>
/// <param name="Definition">The definition the adoption stamped: live framework, the producer's
/// validated dependency record, and the <c>LastCompiledVersion</c> the bytes were uploaded under.</param>
/// <param name="At">When the stamp was written, for the log line that reports it.</param>
public sealed record AdoptedStamp(
    string NodeTypePath,
    long ObservedVersion,
    NodeTypeDefinition Definition,
    DateTimeOffset At);

/// <summary>
/// The result of laying this process's own adoption stamps over an enumeration snapshot —
/// see <see cref="NodeTypeAdoptionRegistry.OverlayOnto"/>.
/// </summary>
/// <param name="Definitions">The definitions to classify from.</param>
/// <param name="Applied">The paths whose definition came from this process's own write because the
/// snapshot provably predated it. 🚨 This is the count that makes an adoption report and a bake
/// report commensurable — see <c>Doc/Architecture/AdoptionAndTheSweepCountDifferentThings</c>.</param>
public sealed record AdoptionOverlay(
    ImmutableDictionary<string, NodeTypeDefinition?> Definitions,
    ImmutableList<string> Applied);

/// <summary>
/// What this process's PREBUILT ADOPTIONS are doing, in both tenses: which NodeTypes have one in
/// flight RIGHT NOW (the interlock that stops the first-build kickoff from racing an adoption that
/// is already under way), and which ones this process has already STAMPED (the ledger that stops
/// the bake sweep from judging an adopted type off a projection that predates the stamp — #3703,
/// <see cref="RecordAdopted"/>).
///
/// <para>Both halves close the same shape of race: a reader is about to decide something about a
/// NodeType from information that is older than an adoption this process has made. The reservation
/// closes it for the KICKOFF, which reads BEFORE the write; the ledger closes it for the SWEEP,
/// which reads after the write but from a source that has not caught up.</para>
///
/// <para><b>The race this closes, measured 2026-08-22.</b> Adopting a prebuilt assembly requires
/// writing the NodeType's node, and that write goes through the type's OWN hub — so
/// <see cref="PrebuiltAssemblySeeder.Seed(MeshWeaver.Messaging.IMessageHub, string, byte[], byte[], string, Microsoft.Extensions.Logging.ILogger, System.Collections.Generic.IReadOnlyDictionary{string, string}, string)"/> ACTIVATES the hub it is about to stamp. Activation is
/// exactly what arms the first-build kickoff (<c>CompilationStatus is null</c> + no usable build ⇒
/// flip Pending), so the seeder's own probe started the very Roslyn compile the adoption exists to
/// avoid:</para>
/// <code>
/// 54.709  MeshNodeStreamCache: opening shared stream for Widget/Thing   ← the seeder
/// 54.728  First-build kickoff: … no usable build — flipping CompilationStatus=Pending
/// 54.7xx  Prebuilt assembly ADOPTED for Widget/Thing … no compile needed
/// 54.7xx  [ReleaseRequestWatcher] … satisfied by the existing current build — no compile dispatched
/// 54.8xx  Compiling assembly for Widget_Thing (disk, 0 NuGet refs)      ← the kickoff's compile,
///                                                                        overwriting the adoption
/// </code>
/// <para>Every visible signal said the adoption worked — it did — and the type was recompiled and
/// re-stamped anyway, milliseconds later, by a compile that had been dispatched before anyone could
/// answer "is there already a build for this?". The release request was correctly SATISFIED; the
/// kickoff simply never asked. So install-time consumption (#1707 slice 3) saved nothing, and a
/// gate that consumes a bake (#1763) ended up judging its own bytes rather than the ones that
/// ship.</para>
///
/// <para><b>Why a reservation and not a re-check.</b> Re-checking the node before running Roslyn
/// narrows the window but cannot close it — the adoption may still land during the check. The
/// reservation is taken BEFORE the seeder touches the node stream, i.e. before the activation that
/// arms the kickoff, so in the seed-activates-the-hub path (the only one where the two can collide)
/// the ordering is a fact rather than a hope.</para>
///
/// <para><b>It DELAYS a kickoff; it never cancels one.</b> The kickoff waits for the reservation to
/// clear and then re-evaluates, so a DECLINED adoption still compiles — no skip-trapdoor. The wait
/// is bounded (<see cref="ReservationWaitBudget"/>): a leaked reservation costs a delay, never an
/// unbuilt type.</para>
///
/// <para>Mesh-scoped singleton (registered in <c>AddGraph</c>), instance maps only — NO static
/// state, exactly like <see cref="NodeTypeCompileParkRegistry"/> beside it.</para>
/// </summary>
public sealed class NodeTypeAdoptionRegistry
{
    /// <summary>
    /// How long a first-build kickoff waits for an in-flight adoption before proceeding anyway.
    /// Generous against a real seed (a bundle read plus one store upload) and short against the
    /// alternative: a reservation that leaked would otherwise strand the type forever, which is a
    /// strictly worse failure than one redundant compile.
    /// </summary>
    public static readonly TimeSpan ReservationWaitBudget = TimeSpan.FromSeconds(30);

    // Reference-counted: two bundles can legitimately carry the same node path, and one of them
    // finishing must not tell the kickoff that the other is done.
    private readonly ConcurrentDictionary<string, int> reserved =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly Subject<string> released = new();

    /// <summary>
    /// Marks <paramref name="nodeTypePath"/> as having an adoption in flight until the returned
    /// handle is disposed. Take it BEFORE opening the type's node stream — after the activation the
    /// kickoff has already been armed and there is nothing left to interlock.
    /// </summary>
    /// <param name="nodeTypePath">The NodeType's mesh path.</param>
    public IDisposable Reserve(string nodeTypePath)
    {
        reserved.AddOrUpdate(nodeTypePath, 1, static (_, count) => count + 1);
        return new Reservation(this, nodeTypePath);
    }

    /// <summary>Whether an adoption is in flight for this path right now.</summary>
    /// <param name="nodeTypePath">The NodeType's mesh path.</param>
    public bool IsReserved(string nodeTypePath) =>
        reserved.TryGetValue(nodeTypePath, out var count) && count > 0;

    /// <summary>
    /// Emits once no adoption is in flight for <paramref name="nodeTypePath"/> — immediately when
    /// none is. Cold.
    ///
    /// <para>Race-free in both directions: the subject is subscribed BEFORE the reservation is
    /// re-checked, so a release landing between the two is not lost.</para>
    /// </summary>
    /// <param name="nodeTypePath">The NodeType's mesh path.</param>
    public IObservable<Unit> WhenClear(string nodeTypePath) =>
        Observable.Defer(() => InlineRxOperators
            // 🚨 SUBSCRIBE FIRST, THEN RE-CHECK — never the other way round. Testing IsReserved and
            // only then subscribing loses a release that lands in between, and the caller pays the
            // FULL wait budget for a reservation that is already gone: a 30-second stall per type,
            // which in a tree of hundreds is the whole job. Merge subscribes its sources in order,
            // so the deferred re-check runs after the subject subscription is live and one of the
            // two legs is guaranteed to answer.
            .MergeInline(
                released
                    .Where(path => string.Equals(path, nodeTypePath, StringComparison.OrdinalIgnoreCase))
                    .Where(_ => !IsReserved(nodeTypePath))
                    .Select(_ => Unit.Default),
                Observable.Defer(() => IsReserved(nodeTypePath)
                    ? Observable.Empty<Unit>()
                    : Observable.Return(Unit.Default)))
            .Take(1)
            // The release fires on the seeding pipeline's thread and the kickoff's continuation
            // writes to a hub — running that inline on the releasing thread is the "work inside a
            // Subscribe callback on the emission thread" shape the compile watcher is explicitly
            // built to avoid.
            .ObserveOn(TaskPoolScheduler.Default));

    // ---- The adoption LEDGER: what this process actually stamped -----------------------------

    // Instance map on a mesh-scoped singleton, exactly like `reserved` above — never static, so its
    // lifetime IS the mesh's and nothing bleeds across tests or partitions.
    private readonly ConcurrentDictionary<string, AdoptedStamp> stamped =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Record that this process stamped <paramref name="definition"/> on
    /// <paramref name="nodeTypePath"/>, over the node as it stood at
    /// <paramref name="observedVersion"/>.
    ///
    /// <para>🚨 <b>Why the process has to remember this at all.</b> The bake sweep decides what to
    /// compile from ONE mesh-wide enumeration (<c>Query&lt;MeshNode&gt;(…).Take(1)</c>), which is a
    /// PROJECTION — eventually consistent, and therefore able to answer with records that predate
    /// writes this same process has already made. On memex's 2026-09-08 00:31 cold boot the seeding
    /// pass adopted 78 assemblies and the sweep ten seconds later classified 201 types
    /// <c>FrameworkStale</c> from a snapshot that still carried the PREVIOUS framework's records
    /// (#3703): 197 compiles instead of ~20, and the reachability that let a short source-discovery
    /// pass turn four adopted <c>Doc/**</c> types into false regressions (#3663).</para>
    ///
    /// <para>Nothing in the classification can see that, because a stale projection and a genuinely
    /// stale record are the SAME bytes. The process's own write is the one fact that distinguishes
    /// them, and it was being thrown away — <c>SeedAll</c> emitted a count and nothing else.</para>
    /// </summary>
    /// <param name="nodeTypePath">The NodeType's mesh path.</param>
    /// <param name="observedVersion">The node version the adoption read BEFORE its own write.</param>
    /// <param name="definition">The definition the adoption stamped.</param>
    public void RecordAdopted(string nodeTypePath, long observedVersion, NodeTypeDefinition definition)
    {
        ArgumentException.ThrowIfNullOrEmpty(nodeTypePath);
        ArgumentNullException.ThrowIfNull(definition);
        var stamp = new AdoptedStamp(
            nodeTypePath, observedVersion, definition, DateTimeOffset.UtcNow);
        // Last writer wins on purpose: two bundles can carry the same node path, and the LATER
        // adoption is the one whose bytes the store key now names.
        stamped.AddOrUpdate(nodeTypePath, stamp, (_, _) => stamp);
    }

    /// <summary>Every stamp this process has written, as a snapshot.</summary>
    public ImmutableDictionary<string, AdoptedStamp> AdoptedStamps =>
        stamped.ToImmutableDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The stamp this process wrote for <paramref name="nodeTypePath"/> when a snapshot taken at
    /// <paramref name="snapshotVersion"/> provably PREDATES it — otherwise null.
    ///
    /// <para>🚨 The ordering is a FACT, not a heuristic, and it is what keeps this from becoming a
    /// stale serve. The adoption stamps the version it read and its own write BUMPS the node, so
    /// <c>snapshotVersion &lt;= ObservedVersion</c> means the snapshot cannot contain that write,
    /// while <c>snapshotVersion &gt; ObservedVersion</c> means it contains that write or something
    /// LATER — an owner refusal (#2813), a recompile, a source change. In the second case the
    /// snapshot is the newer evidence and it wins, so nothing here can outrank a record that has
    /// moved on.</para>
    /// </summary>
    /// <param name="nodeTypePath">The NodeType's mesh path.</param>
    /// <param name="snapshotVersion">The <see cref="MeshNode.Version"/> the enumeration observed.</param>
    public AdoptedStamp? StampSuperseding(string nodeTypePath, long snapshotVersion) =>
        stamped.TryGetValue(nodeTypePath, out var stamp) && snapshotVersion <= stamp.ObservedVersion
            ? stamp
            : null;

    /// <summary>
    /// The stamp this process wrote for <paramref name="nodeTypePath"/> when <paramref name="current"/>
    /// has not moved on from the build that adoption installed — judged by IDENTITY, never by node version.
    ///
    /// <para><b>Why the version is the wrong witness here.</b>
    /// <see cref="StampSuperseding"/> answers "does this snapshot predate the adoption?", which is
    /// true only until the adoption's OWN write lands: that write bumps the node past
    /// <see cref="AdoptedStamp.ObservedVersion"/>, so every read of the record taken after an admitted
    /// adoption reads "not covered", and so does any later bookkeeping write (a Pending flip, a
    /// release request, an adoption stamp).</para>
    ///
    /// <para>The question the gate needs answered is "is the build this process adopted still the
    /// build the record names?". It is: the record carries the stamped build's collection, path,
    /// compiled version (and MVID when the stamp has one), under the live framework. Bookkeeping
    /// writes leave those alone. What does NOT leave them alone — and so is never covered — is a
    /// real change: a different build (a compile or a later adoption replaced the coordinates), a
    /// FORCED release (the operator asked for the live source), or source whose fingerprint moved past
    /// the one the bytes were built from.</para>
    /// </summary>
    /// <param name="nodeTypePath">The NodeType's mesh path.</param>
    /// <param name="current">The record's definition as it stands now.</param>
    /// <param name="liveFramework">The framework this process runs under.</param>
    public AdoptedStamp? StampNaming(
        string nodeTypePath, NodeTypeDefinition? current, string liveFramework)
    {
        if (current is null
            || !stamped.TryGetValue(nodeTypePath, out var stamp))
            return null;
        var adopted = stamp.Definition;
        if (!string.Equals(adopted.CompiledFrameworkVersion, liveFramework, StringComparison.Ordinal))
            return null;
        if (current.RequestedReleaseForce)
            return null;
        // The OWNER already judged exactly this adoption and refused it, or found it behind its
        // source: that verdict is newer than the stamp, and it asked for another build.
        if (OwnerJudgedBehindItsSource(current, adopted))
            return null;
        // Every compile and every adoption stamps CompiledFrameworkVersion with the LIVE framework
        // (the framework identity is fixed for the process), so a newer build can only appear under
        // the live framework; a foreign-framework record is the previous platform's build or a write
        // composed from an older read. A framework rollback is excluded by the adopted-framework
        // check above: a stamp adopted under another framework is never covered here.
        // A DIFFERENT build under the live framework is a newer build (a compile or a later adoption
        // replaced this one) and wins. A record that names NO build, or one of another framework, is
        // not evidence of anything newer: a write composed from an older read of the record (a Pending
        // flip, a hold, a release request) puts the previous coordinates back over the adoption, and
        // the process still knows what it installed.
        if (string.Equals(current.CompiledFrameworkVersion, liveFramework, StringComparison.Ordinal)
            && !string.IsNullOrEmpty(current.LatestAssemblyPath)
            && (!string.Equals(current.LatestAssemblyCollection, adopted.LatestAssemblyCollection, StringComparison.Ordinal)
                || !string.Equals(current.LatestAssemblyPath, adopted.LatestAssemblyPath, StringComparison.Ordinal)
                || current.LastCompiledVersion != adopted.LastCompiledVersion
                // The path is content-addressed, so equal collection + path + compiled version name the
                // same bytes; the MVID is a corroboration. A record that LOST its MVID (a partial
                // clobber) is not a different build — only a present, different MVID is.
                || (adopted.LatestAssemblyMvid is { Length: > 0 }
                    && current.LatestAssemblyMvid is { Length: > 0 }
                    && !string.Equals(current.LatestAssemblyMvid, adopted.LatestAssemblyMvid, StringComparison.Ordinal))))
            return null;
        // A real source change: the live sources' fingerprint moved past the one these bytes were
        // built from. Absent fingerprints compare nothing (unknown is not proven stale).
        if (adopted.AdoptedSourceFingerprint is { Length: > 0 } built
            && current.CurrentSourceFingerprint is { Length: > 0 } live
            && !string.Equals(built, live, StringComparison.Ordinal)
            && !SourcesHaveNotLanded(current, built, live))
            return null;
        return stamp;
    }

    /// <summary>
    /// Whether the live fingerprint is the fold of a source set nobody has established yet: no declared
    /// source query has matched a node here (the #4208 witness the owner's stamp and the seeder ask),
    /// and the record was not built from sources this mesh held.
    ///
    /// <para>Without this a type adopted ahead of its sources read as "the source moved past the adopted
    /// bytes", and the untracked-module gate parked it on an error page over the build this process had
    /// just adopted (MeshWeaver#10347). Sources that WERE here and are gone leave the record dirty; that
    /// is a change, and it stays one. A set that is only partly here is not excused either: a path
    /// missing for good looks the same, and a tracked partition must still compile it.</para>
    /// </summary>
    private static bool SourcesHaveNotLanded(NodeTypeDefinition current, string built, string live)
        => !current.IsDirty
           && !NodeTypeCompilationHelpers.CanJudgeAdoption(built, live, current.CurrentSourceVersions);

    /// <summary>
    /// Whether <paramref name="current"/> records the owner's own verdict that the bytes
    /// <paramref name="adopted"/> stamped are behind the live source
    /// (<see cref="BuildProvenance.AdoptionRefused"/> / <see cref="BuildProvenance.StaleAdopted"/>).
    ///
    /// <para>🚨 A refusal on a mesh that compiles CLEARS the coordinates, and "names no build" is
    /// also what a clobbered record looks like, which <see cref="StampNaming"/> must go on covering.
    /// The verdict is what tells them apart. Without it a refused bundle that carried no source
    /// fingerprint (nothing for the fingerprint clause to compare) read as "covered by this process's
    /// adoption": the Pending the refusal raised for a compile of the live source was handed to
    /// nobody, and the type stood at Pending with no build (MeshWeaver#10087, #10092).</para>
    ///
    /// <para>The verdict is about THIS adoption only when the stamp request is spent and the record
    /// still carries this adoption's module version and fingerprint. A provenance left over from an
    /// earlier adoption (the seeder writes the new bytes and leaves the verdict to the owner) has
    /// the request standing, or names other values, and is not this verdict.</para>
    ///
    /// <para>A STALE build keeps its coordinates, so its verdict also names the framework it was
    /// built for. One written by another generation of a roll says nothing about the bytes this
    /// process adopted for its own framework, and must not un-cover them (MeshWeaver#8440). A
    /// refusal goes by module version alone, which is the same on every generation.</para>
    /// </summary>
    private static bool OwnerJudgedBehindItsSource(NodeTypeDefinition current, NodeTypeDefinition adopted)
        => (current.BuildProvenance is BuildProvenance.AdoptionRefused
            || (current.BuildProvenance is BuildProvenance.StaleAdopted
                && string.Equals(current.CompiledFrameworkVersion, adopted.CompiledFrameworkVersion, StringComparison.Ordinal)))
           && current.RequestedSourceStampAt is null
           && string.Equals(current.AdoptedModuleVersion, adopted.AdoptedModuleVersion, StringComparison.Ordinal)
           && string.Equals(current.AdoptedSourceFingerprint, adopted.AdoptedSourceFingerprint, StringComparison.Ordinal);

    /// <summary>
    /// The overlay's identity clause: the snapshot is newer than the adoption by VERSION, but it
    /// still names a real build (non-empty coordinates) that is NOT a newer build under the live
    /// framework — the previous platform's build the adoption was about to replace. That is a
    /// bookkeeping write (a release request from a public page's slow path, a hold written from a
    /// pre-adoption read), not new evidence about the type: on a provisional pod the adoption's own
    /// stamp is held, so the record keeps naming the old build and every write to it moves only its
    /// version. An empty record (an owner refusal clears the coordinates) is NOT this case and the
    /// snapshot wins, as does any build under the live framework.
    /// </summary>
    private AdoptedStamp? StillNamingThePreAdoptionBuild(string nodeTypePath, NodeTypeDefinition? snapshot)
    {
        if (snapshot is null
            || string.IsNullOrEmpty(snapshot.LatestAssemblyPath)
            || !stamped.TryGetValue(nodeTypePath, out var stamp))
            return null;
        return stamp.Definition.CompiledFrameworkVersion is { Length: > 0 } live
            ? StampNaming(nodeTypePath, snapshot, live)
            : null;
    }

    /// <summary>
    /// Lay this process's own adoption stamps over an enumeration snapshot, so the bake sweep
    /// classifies each type from the NEWER of the two — the projection, or the write this process
    /// made and knows the projection has not seen.
    ///
    /// <para>Pure over its inputs plus the ledger: no hub, no mesh, no I/O, for the same reason
    /// <see cref="NodeTypeBakeStatus.Classify"/> is — every case is unit-testable without a
    /// fixture.</para>
    ///
    /// <para>A path absent from <paramref name="nodes"/> keeps its snapshot definition: with no
    /// version to compare, the overlay cannot establish that the snapshot is older, and an overlay
    /// that applied on faith would be exactly the unconditional trust this ordering rule exists to
    /// refuse.</para>
    /// </summary>
    /// <param name="definitions">The enumeration snapshot's definitions, keyed by path.</param>
    /// <param name="nodes">The same snapshot's nodes — the source of each observed version.</param>
    public AdoptionOverlay OverlayOnto(
        IReadOnlyDictionary<string, NodeTypeDefinition?> definitions,
        IReadOnlyDictionary<string, MeshNode> nodes)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        ArgumentNullException.ThrowIfNull(nodes);

        var applied = ImmutableList.CreateBuilder<string>();
        var result = ImmutableDictionary.CreateBuilder<string, NodeTypeDefinition?>(
            StringComparer.OrdinalIgnoreCase);

        foreach (var (path, definition) in definitions)
        {
            if (nodes.TryGetValue(path, out var node)
                && (StampSuperseding(path, node.Version)
                    ?? StillNamingThePreAdoptionBuild(path, definition)) is { } stamp)
            {
                result[path] = stamp.Definition;
                applied.Add(path);
            }
            else
            {
                result[path] = definition;
            }
        }

        // Ordered, so the line that reports the overlay is stable across boots and diffable.
        return new AdoptionOverlay(
            result.ToImmutable(),
            [.. applied.Order(StringComparer.OrdinalIgnoreCase)]);
    }

    // ---- The BOOT-SEEDING hold: "a boot bundle pass may still adopt ANY type" (#8440) ------------

    private int bootSeeding;
    // Synchronized: two passes' holds can be disposed on different threads at once, and a plain
    // subject's OnNext is not safe to call concurrently (#8440 review).
    private readonly ISubject<Unit> bootSeedingReleased = Subject.Synchronize(new Subject<Unit>());

    /// <summary>
    /// Marks the boot bundle seeding as in flight until the returned handle is disposed.
    ///
    /// <para>🚨 <b>Why a path reservation is not enough</b> (MeshWeaver#8440). <see cref="Reserve"/>
    /// covers one type from the moment ITS seed starts. A boot pass (the image's shelf, the published
    /// root, the declared registries) reaches its types one after the other, minutes apart, and a
    /// type whose seed has not started yet holds no reservation. Measured on the build instance's
    /// platform-4 roll pod, 2026-11-20 14:06:44: the compile watcher parked <c>Essentials/ActionLink</c>
    /// at the untracked-module gate ("no prebuilt build for it landed") 78 ms before the registry pass
    /// ADOPTED it. The park wrote Error, the bake read it, the dependent type went UpstreamFailed, and
    /// readiness was refused on every pod of the roll. Held for the whole pass, the gate waits for the
    /// pass and judges the type after every declared source has been offered for it.</para>
    /// </summary>
    public IDisposable HoldBootSeeding()
    {
        Interlocked.Increment(ref bootSeeding);
        return new BootSeedingHold(this);
    }

    /// <summary>Whether a boot bundle seeding pass is in flight right now.</summary>
    public bool IsBootSeeding => Volatile.Read(ref bootSeeding) > 0;

    /// <summary>
    /// Emits once no boot bundle seeding pass is in flight — immediately when none is. Cold. Same
    /// subscribe-then-re-check ordering as <see cref="WhenClear"/>, for the same reason.
    /// </summary>
    public IObservable<Unit> WhenBootSeedingClear() =>
        Observable.Defer(() => InlineRxOperators
            .MergeInline(
                bootSeedingReleased.Where(_ => !IsBootSeeding),
                Observable.Defer(() => IsBootSeeding
                    ? Observable.Empty<Unit>()
                    : Observable.Return(Unit.Default)))
            .Take(1)
            .ObserveOn(TaskPoolScheduler.Default));

    private void ReleaseBootSeeding()
    {
        Interlocked.Decrement(ref bootSeeding);
        bootSeedingReleased.OnNext(Unit.Default);
    }

    private sealed class BootSeedingHold(NodeTypeAdoptionRegistry owner) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
                owner.ReleaseBootSeeding();
        }
    }

    private void Release(string nodeTypePath)
    {
        // Remove at zero rather than leaving a 0 entry behind: IsReserved reads the count, and a
        // path that is never adopted again would otherwise sit in the map for the process's life.
        reserved.AddOrUpdate(nodeTypePath, 0, static (_, count) => count - 1);
        if (reserved.TryGetValue(nodeTypePath, out var remaining) && remaining <= 0)
            reserved.TryRemove(new KeyValuePair<string, int>(nodeTypePath, remaining));
        released.OnNext(nodeTypePath);
    }

    private sealed class Reservation(NodeTypeAdoptionRegistry owner, string nodeTypePath) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
                owner.Release(nodeTypePath);
        }
    }
}
