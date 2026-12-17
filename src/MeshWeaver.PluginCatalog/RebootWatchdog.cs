using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Linq;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.PluginCatalog;

/// <summary>What one watchdog pass decided — open string constants.</summary>
public static class RebootWatchdogDecision
{
    /// <summary>The wedge predicate does not hold.</summary>
    public const string Healthy = "Healthy";

    /// <summary>The predicate holds and a self-reboot was filed.</summary>
    public const string Fired = "Fired";

    /// <summary>The predicate holds and the rate limit refused a self-reboot — alarmed.</summary>
    public const string Suppressed = "Suppressed";

    /// <summary>The predicate holds but the reboot could not be filed — alarmed.</summary>
    public const string Refused = "Refused";

    /// <summary>The watchdog is disabled on this instance.</summary>
    public const string Disabled = "Disabled";
}

/// <summary>One watchdog pass's answer.</summary>
/// <param name="Decision">A <see cref="RebootWatchdogDecision"/> value.</param>
/// <param name="Detail">The evidence and, when not fired, why.</param>
/// <param name="Path">The reboot request it filed, or null.</param>
public sealed record RebootWatchdogPass(string Decision, string Detail, string? Path = null)
{
    /// <summary>The reboot requests this pass found ENDED as stalled (recently) — each one also a
    /// <c>Critical</c> line, once per request per process. Empty when none (MeshWeaver#6625).</summary>
    public ImmutableList<string> EndedStalled { get; init; } = ImmutableList<string>.Empty;

    /// <summary>
    /// 🚨 Whether this pass's decision is an ALARM — said at <c>Critical</c> (once per distinct evidence and
    /// sentence per process): a self-reboot was filed, or one is needed and none is running, so a person must
    /// look. A wedge whose reboot is already IN FLIGHT is not one — the remedy is running — and is said once
    /// at <c>Warning</c> (MeshWeaver#8970: the pass a minute after every self-reboot alarmed "NOT taken — a
    /// person must act" about the reboot it had just filed).
    /// </summary>
    public bool Alarm { get; init; }
}

/// <summary>
/// 🚨 The instance's own watchdog (<c>Doc/Architecture/InstanceReboot</c> → "Self-trigger"): every
/// <see cref="InstanceRebootOptions.WatchdogInterval"/> it reads the wedge evidence of THIS instance —
/// the load/binding faults components reported (<see cref="WedgeSignals"/>) and the critical NodeTypes
/// in compile Error — applies the EXPLICIT predicate (<see cref="RebootWatchdogRules.Evaluate"/>) and
/// the rate limit (<see cref="RebootWatchdogRules.Admit"/>), and files ONE reboot through
/// <see cref="InstanceReboot.Request"/> as <see cref="InstanceRebootTrigger.Watchdog"/>. No approval
/// (nobody is there to give one when the instance is wedged), but RATE-LIMITED and ALARMED: every
/// firing and every suppressed firing is a <c>Critical</c> log line naming the evidence. A
/// mesh-scoped singleton: its compile-error map is instance state.
/// </summary>
public sealed class RebootWatchdog
{
    private ImmutableDictionary<string, DateTimeOffset> compileErrorSince = ImmutableDictionary<string, DateTimeOffset>.Empty;
    private string? lastAlarm;
    private long lastFiredTicks;
    private string? lastFiredPath;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> stalledAlarmed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The clock. Production reads UTC now; a test moves it.</summary>
    internal Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;

    /// <summary>The name a self-reboot is requested by.</summary>
    public const string RequesterName = "reboot-watchdog";

    /// <summary>Arms the watchdog on the mesh hub of this process.</summary>
    internal IObservable<Unit> Arm(IMessageHub meshHub)
    {
        var options = meshHub.ServiceProvider.GetService<InstanceRebootOptions>() ?? new InstanceRebootOptions();
        if (!options.WatchdogEnabled || options.WatchdogInterval <= TimeSpan.Zero)
            return Observable.Return(Unit.Default);
        var logger = meshHub.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger<RebootWatchdog>();
        // 🚨 The watchdog lives exactly as long as the hub it reads from (#7496). Its interval used to
        // tick on after the hub's service scope (or a parent scope) was disposed ahead of the hub's own
        // disposables — measured on a portal pod going down — and the next pass's first resolve threw
        // ObjectDisposedException from INSIDE the selector, outside the per-pass Catch, ending the loop
        // as "[RebootWatchdog] stopped" at Error on every pod stop.
        var tornDown = meshHub.RunLevelChanged.Where(level => level > MessageHubRunLevel.Started).Take(1);
        meshHub.RegisterForDisposal(meshHub.RunLevelChanged
            .Where(level => level >= MessageHubRunLevel.Started)
            .Take(1)
            .Where(level => level == MessageHubRunLevel.Started)
            .SelectMany(_ => Observable.Interval(options.WatchdogInterval))
            // A hub that starts winding down takes no further pass.
            .TakeUntil(tornDown)
            // Deferred, so a pass that cannot even START (its first resolve) is that pass's fault —
            // caught and classified below — never the selector's, which would end the loop at Error.
            .Select(_ => Observable.Defer(() => Evaluate(meshHub)).Catch((Exception ex) =>
                HubDisposingException.IsDisposedContainer(ex)
                    // The container is gone, so no later pass can run either: the loop ENDS here, said
                    // once at Debug. Classified, never swallowed — any other fault still warns.
                    ? Observable.Throw<RebootWatchdogPass>(new WatchdogTornDownException(ex))
                    : PassFaulted(ex)))
            .Concat()
            .Subscribe(
                _ => { },
                ex =>
                {
                    if (ex is WatchdogTornDownException)
                        logger?.LogDebug(ex.InnerException,
                            "[RebootWatchdog] ended on {Hub}: its service scope was disposed (the hub is being torn down)",
                            meshHub.Address);
                    else
                        logger?.LogError(ex, "[RebootWatchdog] stopped on {Hub}", meshHub.Address);
                }));
        return Observable.Return(Unit.Default);

        IObservable<RebootWatchdogPass> PassFaulted(Exception ex)
        {
            logger?.LogWarning(ex, "[RebootWatchdog] a pass faulted; the next pass evaluates again");
            return Observable.Empty<RebootWatchdogPass>();
        }
    }

    /// <summary>The watchdog's own end: its hub's service scope is gone, so no pass can run again.</summary>
    private sealed class WatchdogTornDownException(Exception cause)
        : Exception("the watchdog's hub service scope was disposed", cause);

    /// <summary>One pass: read the evidence, decide, and file (or alarm). Cold; emits ONE pass.</summary>
    public IObservable<RebootWatchdogPass> Evaluate(IMessageHub meshHub)
    {
        var options = meshHub.ServiceProvider.GetService<InstanceRebootOptions>() ?? new InstanceRebootOptions();
        var logger = meshHub.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger<RebootWatchdog>();
        if (!options.WatchdogEnabled)
            return Observable.Return(new RebootWatchdogPass(RebootWatchdogDecision.Disabled, "the watchdog is disabled (Reboot:WatchdogEnabled)"));
        var signals = meshHub.ServiceProvider.GetService<WedgeSignals>()?.Snapshot() ?? ImmutableList<WedgeSignal>.Empty;
        return CriticalCompileErrors(meshHub, options)
            .SelectMany(inError =>
            {
                var now = Clock();
                // Passes run one at a time (Concat), so this read-fold-write has a single writer.
                var current = RebootWatchdogRules.FoldCompileErrors(Volatile.Read(ref compileErrorSince), inError, now);
                Volatile.Write(ref compileErrorSince, current);
                var verdict = RebootWatchdogRules.Evaluate(signals, current, now, options);
                if (verdict is null)
                {
                    Volatile.Write(ref lastAlarm, null);
                    return Observable.Return(new RebootWatchdogPass(RebootWatchdogDecision.Healthy, "the wedge predicate does not hold"));
                }
                // The listing of previous reboots trails the store by seconds, so THIS process also
                // remembers its own last firing — a pass right after a firing can never fire again.
                var firedHere = Interlocked.Read(ref lastFiredTicks);
                if (firedHere != 0 && now - new DateTimeOffset(firedHere, TimeSpan.Zero) < options.WatchdogMinInterval)
                {
                    var firedAt = new DateTimeOffset(firedHere, TimeSpan.Zero);
                    // 🚨 The reboot this process filed is the remedy. While it is still running (open, and
                    // not stalled by its declared window) the evidence it was filed on is EXPECTED to hold,
                    // so the pass waits for it — said at Warning, never the Critical "a person must act"
                    // (MeshWeaver#8970). Once it has ended, or cannot be read, and the evidence still holds,
                    // a person must act: Critical, as before.
                    return OwnRebootInFlight(meshHub, Volatile.Read(ref lastFiredPath), now, options).Select(inFlight =>
                    {
                        if (inFlight is not null)
                        {
                            var waiting = $"rate-limited: this process filed a self-reboot at {firedAt:u} ({inFlight}) and it is still "
                                          + "in progress — waiting for it";
                            WedgeLine(logger, verdict, $"WEDGED, self-reboot in progress — {waiting}", LogLevel.Warning);
                            return new RebootWatchdogPass(RebootWatchdogDecision.Suppressed, $"{verdict.Evidence} — {waiting}");
                        }
                        var why = $"rate-limited: this process filed a self-reboot at {firedAt:u} — at most one per "
                                  + $"{options.WatchdogMinInterval.TotalHours:0.#} h; a person must act (reboot_instance or the Reboot button)";
                        WedgeLine(logger, verdict, $"WEDGED, self-reboot NOT taken — {why}");
                        return new RebootWatchdogPass(RebootWatchdogDecision.Suppressed, $"{verdict.Evidence} — {why}") { Alarm = true };
                    });
                }
                return PreviousReboots(meshHub, now, options).SelectMany(previous =>
                {
                    // 🚨 A stalled request no longer holds the self-reboot back (MeshWeaver#6625) — and that is
                    // never silent: each one is a Critical line naming it and why.
                    var endedStalled = previous.Where(r => r.Terminal && r.Stalled is not null).ToImmutableList();
                    foreach (var stalled in endedStalled)
                        AlarmStalled(logger, stalled);
                    var named = endedStalled.Select(r => r.Path).ToImmutableList();
                    var (fire, why) = RebootWatchdogRules.Admit(verdict, previous, now, options);
                    if (!fire)
                    {
                        // A reboot READ as in progress (open, its state a reading rather than a fallback) is
                        // the remedy running: Warning. Anything else that holds the self-reboot back — a recent
                        // or repeated self-reboot, a request that could not be read — needs a person: Critical.
                        // The SAME record Admit's first rule refused on (the first open one), so the label and
                        // the reason it carries always agree.
                        var inFlight = previous.FirstOrDefault(r => !r.Terminal) is { Unverified: false };
                        WedgeLine(logger, verdict,
                            inFlight ? $"WEDGED, a reboot is in progress — {why}" : $"WEDGED, self-reboot NOT taken — {why}",
                            inFlight ? LogLevel.Warning : LogLevel.Critical);
                        return Observable.Return(new RebootWatchdogPass(RebootWatchdogDecision.Suppressed, $"{verdict.Evidence} — {why}")
                        {
                            EndedStalled = named,
                            Alarm = !inFlight,
                        });
                    }
                    return InstanceReboot.Request(meshHub, new InstanceRebootRequest
                        {
                            Reason = $"the instance's watchdog found it wedged: {verdict.Evidence}",
                            RequestedBy = RequesterName,
                            Trigger = InstanceRebootTrigger.Watchdog,
                            WedgeEvidence = verdict.Evidence,
                            WedgeFingerprint = verdict.Fingerprint,
                            Wedged = true,
                        })
                        .Select(ticket =>
                        {
                            if (!ticket.Accepted)
                            {
                                WedgeLine(logger, verdict, $"WEDGED, and the self-reboot could not be filed — {ticket.Refusal}");
                                return new RebootWatchdogPass(RebootWatchdogDecision.Refused, $"{verdict.Evidence} — {ticket.Refusal}")
                                {
                                    EndedStalled = named,
                                    Alarm = true,
                                };
                            }
                            Volatile.Write(ref lastFiredPath, ticket.Path);
                            Interlocked.Exchange(ref lastFiredTicks, now.UtcTicks);
                            // Always said, never deduplicated: a self-reboot is the event an operator must see.
                            logger?.LogCritical(
                                "[RebootWatchdog] WEDGED — SELF-REBOOT filed at {Path}: {Evidence} (fingerprint {Fingerprint}; "
                                + "at most one per {Hours} h)", ticket.Path, verdict.Evidence, verdict.Fingerprint,
                                options.WatchdogMinInterval.TotalHours);
                            return new RebootWatchdogPass(RebootWatchdogDecision.Fired, verdict.Evidence, ticket.Path)
                            {
                                EndedStalled = named,
                                Alarm = true,
                            };
                        });
                });
            });
    }

    /// <summary>A Critical line naming a stalled reboot request the rate limit no longer counts as in
    /// progress — once per request per process.</summary>
    private void AlarmStalled(ILogger? logger, RebootRecord stalled)
    {
        if (!stalledAlarmed.TryAdd(stalled.Path, 0))
            return;
        logger?.LogCritical(
            "[RebootWatchdog] the reboot request {Path} ({Trigger}, requested {RequestedAt:u}) had STALLED and its owner ended it "
            + "as Failed — it no longer holds a self-reboot back: {Why}.",
            stalled.Path, stalled.Trigger, stalled.RequestedAt, stalled.Stalled);
    }

    /// <summary>A wedge line — once per distinct (evidence, reason) per process, so a pass every minute does not
    /// flood. <c>Critical</c> when a person must act; <c>Warning</c> while a reboot is in progress.</summary>
    private void WedgeLine(ILogger? logger, WedgeVerdict verdict, string sentence, LogLevel level = LogLevel.Critical)
    {
        var key = $"{verdict.Fingerprint}|{sentence}";
        if (string.Equals(Interlocked.Exchange(ref lastAlarm, key), key, StringComparison.Ordinal))
            return;
        logger?.Log(level, "[RebootWatchdog] {Sentence}. Evidence: {Evidence} (fingerprint {Fingerprint})",
            sentence, verdict.Evidence, verdict.Fingerprint);
    }

    /// <summary>
    /// The path of the self-reboot this process filed when it is still IN FLIGHT — read from its own node
    /// stream (authoritative, never a listing): open, and not stalled by its declared execution window
    /// (<see cref="InstanceReboot.Stalled"/>). Null when it has ended, has stalled, or cannot be read —
    /// each of which leaves the wedge to a person, so the pass alarms.
    /// </summary>
    private static IObservable<string?> OwnRebootInFlight(IMessageHub meshHub, string? path, DateTimeOffset now, InstanceRebootOptions options)
    {
        if (path is null)
            return Observable.Return<string?>(null);
        // Deferred, so a fault while composing the read (a resolve, the impersonation guard) reaches the
        // Catch below and degrades to "not in flight" — the Critical side — like every other unreadable read.
        return Observable.Defer(() =>
            {
                var access = meshHub.ServiceProvider.GetService<AccessService>();
                return access.RunAsSystem(() => meshHub.GetMeshNodeStream(path).FirstAsync().Timeout(ActivationRecycle.ReadBudget));
            })
            .Select(node => node.ContentAs<InstanceRebootRequest>(meshHub.JsonSerializerOptions) is { } request
                            && !InstanceRebootStatus.IsTerminal(request.Status)
                            && InstanceReboot.Stalled(request, now, options.ExecutionWindow, RetryUnit(meshHub)) is null
                ? path
                : null)
            .Catch((Exception _) => Observable.Return<string?>(null));
    }

    /// <summary>The retry unit a request's stall is judged with — the catalog's reconcile safety net.</summary>
    private static TimeSpan RetryUnit(IMessageHub meshHub)
    {
        var catalog = meshHub.ServiceProvider.GetService<PluginCatalogOptions>() ?? new PluginCatalogOptions();
        return catalog.ReconcileSafetyNetInterval > TimeSpan.Zero ? catalog.ReconcileSafetyNetInterval : TimeSpan.Zero;
    }

    /// <summary>The critical NodeTypes in compile Error now, or null when the reading could not be made
    /// (which resets the "continuously" map — no evidence is not evidence of a wedge).</summary>
    private static IObservable<IReadOnlyCollection<string>?> CriticalCompileErrors(IMessageHub meshHub, InstanceRebootOptions options)
    {
        if (options.CriticalNamespaces.IsDefaultOrEmpty)
            return Observable.Return<IReadOnlyCollection<string>?>(ImmutableList<string>.Empty);
        var mesh = meshHub.ServiceProvider.GetRequiredService<IMeshService>();
        var access = meshHub.ServiceProvider.GetService<AccessService>();
        return options.CriticalNamespaces.ToObservable()
            .Select(ns => access.RunAsSystem(() => mesh.Query<MeshNode>(MeshQueryRequest.FromQuery(
                        $"namespace:{ns} scope:descendants nodeType:{MeshNode.NodeTypePath} content.compilationStatus:Error"))
                    .Take(1)
                    .Timeout(ActivationRecycle.ReadBudget))
                .Select(change => change.Items.Select(n => n.Path).ToImmutableList()))
            .Concat()
            .ToList()
            .Select(lists => (IReadOnlyCollection<string>?)lists.SelectMany(l => l).Distinct(StringComparer.Ordinal).ToImmutableList())
            .Catch((Exception _) => Observable.Return<IReadOnlyCollection<string>?>(null));
    }

    /// <summary>
    /// The reboots on record, from a LISTING of the request namespace. 🚨 A request the listing does not
    /// show as finished is read from its OWN node stream (the authoritative state — never a stale listing
    /// deciding a reboot) and judged by its declared execution window (<see cref="InstanceReboot.Stalled"/>,
    /// MeshWeaver#6625): a STALLED request is recorded with why, so it no longer counts as in progress.
    /// That read also activates the request's own hub, which resumes its executor. A listing that cannot
    /// be read answers one OPEN placeholder, which refuses the firing — the safe side for a reboot; a
    /// single request that cannot be read counts as open (not stalled), for the same reason.
    /// </summary>
    /// <summary>
    /// 🚨 A request that looks stalled is never simply IGNORED (#6625 review): it would stay eligible for
    /// the faulted-restart re-arm, and the original and its replacement could both roll. The watchdog asks
    /// the request's OWNER to end it (<see cref="InstanceReboot.RequestEndIfStalled"/>) and waits for the
    /// owner's answer — the version after the question, with the question cleared. Only an owner-confirmed
    /// terminal transition releases the self-reboot; a request the owner kept open, or an answer that did
    /// not come within the read budget, still counts as in progress.
    /// </summary>
    private static IObservable<RebootRecord> OwnerConfirmed(IMessageHub meshHub, AccessService? access, string path,
        RebootRecord stalled, DateTimeOffset now, Func<string, InstanceRebootRequest, RebootRecord> record) =>
        InstanceReboot.RequestEndIfStalled(meshHub, path, now)
            .SelectMany(asked => access.RunAsSystem(() => meshHub.GetMeshNodeStream(path))
                .Where(n => n.Version > asked.Version)
                .Select(n => n.ContentAs<InstanceRebootRequest>(meshHub.JsonSerializerOptions))
                .Where(r => r is not null && (r.RequestedEndIfStalledAt is null || InstanceRebootStatus.IsTerminal(r.Status)))
                .FirstAsync()
                .Timeout(ActivationRecycle.ReadBudget))
            .Select(answered => InstanceRebootStatus.IsTerminal(answered!.Status)
                ? record(path, answered)
                : record(path, answered) with { Stalled = null })
            .Catch((Exception _) => Observable.Return(stalled with { Stalled = null, Unverified = true }));

    private static IObservable<ImmutableList<RebootRecord>> PreviousReboots(IMessageHub meshHub, DateTimeOffset now, InstanceRebootOptions options)
    {
        var mesh = meshHub.ServiceProvider.GetRequiredService<IMeshService>();
        var access = meshHub.ServiceProvider.GetService<AccessService>();
        var retryUnit = RetryUnit(meshHub);
        RebootRecord Record(string path, InstanceRebootRequest request) =>
            new(path, request.Trigger, request.RequestedAt, request.WedgeFingerprint, InstanceRebootStatus.IsTerminal(request.Status))
            {
                // Open: whether it looks stalled now. Ended: whether it was ENDED as stalled — read from the
                // persisted marker, so a request ended by the reconcile pass or another process before this
                // watchdog read it is still named (#6625 review); only a recent end is alarmed on.
                Stalled = InstanceRebootStatus.IsTerminal(request.Status)
                    ? request.CompletedAt is { } completed && now - completed <= options.WatchdogRepeatWindow
                        ? InstanceReboot.EndedAsStalled(request)
                        : null
                    : InstanceReboot.Stalled(request, now, options.ExecutionWindow, retryUnit),
            };
        return access.RunAsSystem(() => mesh.Query<MeshNode>(MeshQueryRequest.FromQuery(
                    $"namespace:{InstanceRebootRequest.Namespace} scope:children nodeType:{InstanceRebootRequest.NodeType}"))
                .Take(1)
                .Timeout(ActivationRecycle.ReadBudget))
            .SelectMany(change => change.Items
                .Select(n => (n.Path, Request: n.ContentAs<InstanceRebootRequest>(meshHub.JsonSerializerOptions)))
                .Where(x => x.Request is not null)
                .ToObservable()
                // A terminal status is final, so a listing that says so is right; anything else is read live.
                .Select(x => InstanceRebootStatus.IsTerminal(x.Request!.Status)
                    ? Observable.Return(Record(x.Path, x.Request))
                    // FirstAsync, never Take(1): a stream that COMPLETES empty (a synchronization stream
                    // disposed during teardown) must reach the Catch below and count the request as
                    // open — Take(1) would complete normally and ToList would silently drop it.
                    : access.RunAsSystem(() => meshHub.GetMeshNodeStream(x.Path).FirstAsync().Timeout(ActivationRecycle.ReadBudget))
                        .SelectMany(node => node.ContentAs<InstanceRebootRequest>(meshHub.JsonSerializerOptions) is { } live
                            // Only an OPEN request that looks stalled goes to its owner; an ended one is final.
                            ? Record(x.Path, live) is { Terminal: false, Stalled: not null } stalled
                                ? OwnerConfirmed(meshHub, access, x.Path, stalled, now, Record)
                                : Observable.Return(Record(x.Path, live))
                            : Observable.Return(Record(x.Path, x.Request) with { Stalled = null, Unverified = true }))
                        .Catch((Exception _) => Observable.Return(Record(x.Path, x.Request) with { Stalled = null, Unverified = true })))
                .Concat()
                .ToList()
                .Select(records => records.ToImmutableList()))
            .Catch((Exception ex) => Observable.Return(ImmutableList.Create(new RebootRecord(
                InstanceRebootRequest.Namespace, "unknown", DateTimeOffset.MinValue, null, false) { Unverified = true })
                .Select(r => r with { Path = $"{InstanceRebootRequest.Namespace} (unreadable: {ex.GetType().Name})" })
                .ToImmutableList()));
    }
}
