using System.Reactive.Linq;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Hosting;

/// <summary>
/// 🚨 <b>A read of a type that is BUILT but not yet REGISTERED here waits for its registration —
/// it does not answer untyped (Systemorph/MeshWeaver.Plugins#2799).</b>
///
/// <para>A dynamic NodeType's content CLR type enters <see cref="IMeshContentTypeRegistry"/> when
/// one of its instances activates on this replica, or when the registration-only pass
/// (<see cref="DynamicContentTypeRegistrar"/>) reaches it — and that pass runs only after the boot's
/// bake barrier. Readers do not wait for either: measured on memex-cloud (pod
/// <c>884964bb7-6gv59</c>, 2026-10-09), 132 of 134 untyped reads happened at 19:48:37.3, half a
/// second before the pre-warmer even started, from boot-time readers (standing watches on
/// <c>Ops/Status/*</c>, a <c>Posts</c> query, the install records) of types whose bytes were all on
/// the replica (<c>alreadyBaked=414</c>, <c>compiled=0</c>). Gating readiness cannot help those:
/// they are this process's own hosted services, not traffic. So the stream cache's read seams ask
/// this service before they hand out untyped content, and wait for the answer.</para>
///
/// <para><b>What it does, per type, once for as long as the type's record stands:</b> read the type's NodeType record from the store
/// (as system — infrastructure, not a user read) and run
/// <see cref="DynamicContentTypeRegistrar.RegisterType"/>: the record's own claim of a usable build,
/// the identity-checked bytes from the assembly store (refetched from the shipped bundle when this
/// replica lacks them), a configuration load from that EXISTING assembly and one transient probe.
/// <b>Never a compile and never a record write</b> — exactly the pass's route, which is why it may
/// run on a read where the enrichment path must not (<c>ContentTypeRegistration</c>'s remarks). A
/// type with no usable build answers <see cref="ContentTypeRegistrationStatus.NotBaked"/> at once
/// and the read degrades as before; compiling it stays the first activation's job.</para>
///
/// <para><b>Why the boot-barrier concern does not apply:</b> the pass waited for the barrier so a
/// probe would never meet an adopted-but-not-yet-loadable file and trip the loader's bad-image
/// delete. Store writes are atomic (temp file + rename, MeshWeaver#1387), and the probe loads only
/// bytes whose MVID IS the record's published build (<c>ServedBuildIdentity</c>); anything else is
/// <see cref="ContentTypeRegistrationStatus.StaleBytes"/> or
/// <see cref="ContentTypeRegistrationStatus.BytesMissing"/> and nothing is loaded.</para>
///
/// <para><b>Bounded.</b> One attempt per type, coalesced across every concurrent reader through an
/// instance <see cref="PromiseCache{TKey,TValue}"/>; the load and the probe run on the
/// <see cref="IoPoolNames.FileSystem"/> pool inside the registrar. A verdict is kept until the
/// type's record changes. It was read from that record, so it says nothing about the next one:
/// "no build" is the ordinary answer while a replica boots on a new framework, and it used to
/// outlive the bake that built the type (#10280). The mesh's own invalidation feed names the change,
/// whichever process made it; nothing polls, and the next READ is what asks again.
/// <see cref="ContentTypeRegistrationStatus.Faulted"/> is not kept at all: it is a failure of this
/// replica rather than a verdict about the type, so the next read asks again. The record read carries the same budget as the pass's enumeration
/// (<see cref="RecordReadBudget"/>): a read must never wait on a store that does not answer, and an
/// expired budget is a named <see cref="ContentTypeRegistrationStatus.Faulted"/> outcome, logged.</para>
///
/// <para>Registered by <see cref="PreWarmServiceCollectionExtensions.AddDynamicTypePreWarming"/>
/// beside the pass. A host without it keeps the old behaviour: the seams degrade and the late
/// re-type waits for a registration. A mesh-scoped instance singleton, never static.</para>
/// </summary>
public sealed class ContentTypeOnDemandRegistration : IDisposable
{
    /// <summary>How long the one NodeType-record read may take before the attempt is Faulted.</summary>
    public static readonly TimeSpan RecordReadBudget = TimeSpan.FromSeconds(30);

    private readonly ILogger<ContentTypeOnDemandRegistration> logger;
    private readonly IDisposable? recordChanges;
    private readonly IDisposable? feedGaps;

    // Replaced as a whole when the feed declares a gap; every use works on the instance it read.
    private volatile PromiseCache<string, ContentTypeRegistrationOutcome> attempts = NewAttempts();

    // Attempts of EnsurePublishedBuild in flight; each is released with its outcome.
    private readonly PromiseCache<string, ContentTypeRegistrationOutcome> refreshes = NewAttempts();

    /// <summary>Creates the service and listens for changes to the records its answers were read from.</summary>
    /// <param name="logger">Where each attempt's one line goes.</param>
    /// <param name="invalidations">
    /// The mesh's invalidation feed, which announces every process's commits. A host without one keeps
    /// each answer for the process.
    /// </param>
    public ContentTypeOnDemandRegistration(
        ILogger<ContentTypeOnDemandRegistration> logger,
        IMeshInvalidationFeed? invalidations = null)
    {
        this.logger = logger;
        // An attempt still in flight is forgotten too: it may have read the record before the change.
        // The readers already waiting on it get its answer; the next read starts a fresh one.
        recordChanges = invalidations?.Subscribe(change => attempts.Invalidate(change.Path));
        // Commits of other processes were lost, and which ones is unknown: every kept answer is suspect.
        feedGaps = invalidations?.Gaps.Subscribe(_ => attempts = NewAttempts());
    }

    private static PromiseCache<string, ContentTypeRegistrationOutcome> NewAttempts() =>
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Mesh teardown: stops listening.</summary>
    public void Dispose()
    {
        recordChanges?.Dispose();
        feedGaps?.Dispose();
    }

    /// <summary>
    /// The outcome of registering <paramref name="nodeTypePath"/>'s content type on this process —
    /// immediately <see cref="ContentTypeRegistrationStatus.AlreadyRegistered"/> when it already
    /// resolves, otherwise the (shared) attempt. Always terminates with exactly one outcome and never
    /// errors: a fault is a <see cref="ContentTypeRegistrationStatus.Faulted"/> outcome.
    /// </summary>
    /// <param name="mesh">The mesh hub whose registry, store and compilation service are used.</param>
    /// <param name="nodeTypePath">The NodeType whose content type is wanted.</param>
    public IObservable<ContentTypeRegistrationOutcome> EnsureRegistered(IMessageHub mesh, string nodeTypePath)
    {
        var registry = mesh.ServiceProvider.GetService<IMeshContentTypeRegistry>();
        if (registry is not null && registry.TryResolveByNodeType(nodeTypePath, out _))
            return Observable.Return(new ContentTypeRegistrationOutcome(
                nodeTypePath, ContentTypeRegistrationStatus.AlreadyRegistered));

        // The connection is OWNED by the mesh hub whose services the attempt resolves, so the
        // mesh's disposal releases an attempt still in flight.
        var kept = attempts;
        var attempt = kept.GetOrAdd(nodeTypePath, path => Attempt(mesh, path)
            .Replay(1)
            .AutoConnectOwnedBy(mesh, nameof(ContentTypeOnDemandRegistration)));
        return attempt.Do(outcome =>
        {
            // A failure of THIS replica, not a verdict about the type: the next read asks again.
            // Pair-exact, so a fresh attempt another reader already started is never dropped.
            if (outcome.Status is ContentTypeRegistrationStatus.Faulted)
                kept.Release(nodeTypePath, attempt);
        });
    }

    /// <summary>
    /// Registers the build of <paramref name="nodeTypePath"/>'s content type that its record publishes
    /// NOW, replacing an older one this process still holds (MeshWeaver#10438).
    ///
    /// <para>A release does not reach the registry by itself: only an instance activating here on the
    /// new build registers it, and <see cref="EnsureRegistered"/> is satisfied by any build it finds.
    /// So a process where no instance has activated since the release keeps answering with the older
    /// record. A caller that must know the CURRENT members (a repository import, which refuses a
    /// member the type lacks) asks here.</para>
    ///
    /// <para>The same route and the same limits as <see cref="EnsureRegistered"/>: no compile, no
    /// record write, one outcome, no error. Concurrent callers share one attempt; its answer is not
    /// kept, because an older build may be registered again.</para>
    /// </summary>
    /// <param name="mesh">The mesh hub whose registry, store and compilation service are used.</param>
    /// <param name="nodeTypePath">The NodeType whose published content type is wanted.</param>
    /// <returns><see cref="ContentTypeRegistrationStatus.Registered"/> when the registry's answer was
    /// replaced; <see cref="ContentTypeRegistrationStatus.AlreadyRegistered"/> when it was current.</returns>
    public IObservable<ContentTypeRegistrationOutcome> EnsurePublishedBuild(IMessageHub mesh, string nodeTypePath) =>
        Observable.Defer(() =>
        {
            var attempt = refreshes.GetOrAdd(nodeTypePath, path => Attempt(mesh, path, replaceOlderBuild: true)
                .Replay(1)
                .AutoConnectOwnedBy(mesh, nameof(ContentTypeOnDemandRegistration)));
            return attempt.Do(_ => refreshes.Release(nodeTypePath, attempt));
        });

    private IObservable<ContentTypeRegistrationOutcome> Attempt(
        IMessageHub mesh, string path, bool replaceOlderBuild = false)
    {
        // 🚨 The record is read from the STORE — the authority — never from a query (eventually
        // consistent: a stale or incomplete snapshot would be cached here as a NotBaked verdict until
        // the record changes again) and never through the NodeType's own stream (whose first touch can drive the
        // enrichment path, i.e. a compile). Null from the store means the record does not exist,
        // which IS a verdict; a fault or an expired budget is Faulted and released for retry.
        var storage = mesh.ServiceProvider.GetService<IStorageAdapter>();
        if (storage is null)
            return Observable.Return(new ContentTypeRegistrationOutcome(
                path, ContentTypeRegistrationStatus.NotBaked, "no storage adapter on this mesh"));
        var accessService = mesh.ServiceProvider.GetService<AccessService>();
        var startedAt = DateTimeOffset.UtcNow;
        return accessService.RunAsSystem(
                () => storage
                    .Read(path, mesh.JsonSerializerOptions)
                    .Take(1)
                    .Timeout(RecordReadBudget))
            .SelectMany(record => NotADeclaration(record, mesh.JsonSerializerOptions) is { } occupant
                ? Observable.Return(new ContentTypeRegistrationOutcome(path, ContentTypeRegistrationStatus.NotBaked, occupant))
                : DynamicContentTypeRegistrar.RegisterType(
                    mesh,
                    DynamicTypePreWarmer.DynamicTypesOf(record is null ? [] : [record], mesh.JsonSerializerOptions, logger),
                    path, logger, replaceOlderBuild))
            .Take(1)
            .DefaultIfEmpty(new ContentTypeRegistrationOutcome(
                path, ContentTypeRegistrationStatus.Faulted, "the NodeType record read completed without an answer"))
            .Catch<ContentTypeRegistrationOutcome, Exception>(ex => Observable.Return(
                new ContentTypeRegistrationOutcome(
                    path, ContentTypeRegistrationStatus.Faulted, $"{ex.GetType().Name}: {ex.Message}")))
            .Do(outcome =>
            {
                var elapsed = DateTimeOffset.UtcNow - startedAt;
                if (outcome.Status is ContentTypeRegistrationStatus.Faulted)
                    logger.LogWarning(
                        "ContentTypeOnDemandRegistration: registering {TypePath} for a read FAULTED after {Elapsed} — "
                        + "{Detail}. The read answers untyped; the next read of this type asks again",
                        path, elapsed, outcome.Detail);
                else
                    logger.LogInformation(
                        "ContentTypeOnDemandRegistration: {TypePath} → {Status} in {Elapsed} for a read ({Detail}). "
                        + "Nothing was compiled and no NodeType record was written",
                        path, outcome.Status, elapsed, outcome.Detail ?? "-");
            });
    }

    /// <summary>
    /// 🚨 The occupant of a NodeType path that is PROVABLY not a declaration — the dangling-NodeType
    /// collision (<c>Doc/Architecture/DanglingNodeTypes</c>, hole C; #6525) — as the sentence this
    /// attempt's outcome carries, or null for anything that may be one.
    ///
    /// <para>A read asks for the type an instance NAMES, so the path can hold any node: a Store
    /// plugin root sits at the bare <c>Feedback</c> while its NodeType lives at
    /// <c>Feedback/Feedback</c>. That occupant is a normal input here, not a conversion fault, so it
    /// is judged by the same one-sided predicate the write and activation boundaries use — which
    /// converts WITHOUT a logger — and is never handed to <see cref="DynamicTypePreWarmer.DynamicTypesOf"/>,
    /// whose logger reports an unconvertible NodeType record at Error (the right call for its own
    /// <c>nodeType:NodeType</c> enumeration, and a subject-free false alarm for this one).</para>
    /// </summary>
    internal static string? NotADeclaration(MeshNode? record, System.Text.Json.JsonSerializerOptions options) =>
        record is not null && NodeTypeDeclarationProbe.IsProvablyNotADeclaration(record, options)
            ? NodeTypeDeclarationProbe.Describe(record)
              + ", not a NodeType declaration — an instance naming this path as its type meets the "
              + "dangling-NodeType collision (Doc/Architecture/DanglingNodeTypes); nothing to register from"
            : null;
}
