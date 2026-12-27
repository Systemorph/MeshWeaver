using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeshWeaver.Mesh.Threading;
using Microsoft.Extensions.Logging;
using MeshWeaver.Messaging;

namespace MeshWeaver.Mesh;

/// <summary>
/// The boot phases <see cref="BootProgress"/> reports. An OPEN vocabulary (policy
/// <c>open-vocabulary-string-constants</c>): a reader shows an id it does not know by its
/// <see cref="BootPhase.Title"/> rather than refusing it.
/// </summary>
public static class BootPhaseIds
{
    /// <summary>The NodeType bake the default install waits for before it starts.</summary>
    public const string Bake = "bake";

    /// <summary>Registering this installation with its plugin registry — which, for an OPEN
    /// registration, waits for the owner's consent in the GUI.</summary>
    public const string Register = "register";

    /// <summary>Listing the selected packages from the configured sources (the module set).</summary>
    public const string Resolve = "resolve";

    /// <summary>Downloading and landing the compiled modules of the packages not installed yet.</summary>
    public const string Modules = "modules";

    /// <summary>Installing each package's nodes.</summary>
    public const string Content = "content";

    /// <summary>The restart that activates newly landed modules (restart-as-activation).</summary>
    public const string Activate = "activate";
}

/// <summary>The states of a <see cref="BootPhase"/>. Open vocabulary.</summary>
public static class BootStepStates
{
    /// <summary>Not started.</summary>
    public const string Pending = "pending";
    /// <summary>In progress.</summary>
    public const string Running = "running";
    /// <summary>Finished.</summary>
    public const string Done = "done";
    /// <summary>Finished with an error that is named in <see cref="BootPhase.Detail"/>.</summary>
    public const string Failed = "failed";
    /// <summary>Nothing to do in this boot.</summary>
    public const string Skipped = "skipped";
}

/// <summary>The states of one <see cref="BootModuleStep"/>. Open vocabulary.</summary>
public static class BootModuleStates
{
    /// <summary>Waiting for a landing slot.</summary>
    public const string Queued = "queued";
    /// <summary>Downloading or landing now.</summary>
    public const string Running = "running";
    /// <summary>The bytes landed; the module loads at the next process start.</summary>
    public const string Landed = "landed";
    /// <summary>Nothing to land: the module on the volume already is the served one.</summary>
    public const string Current = "current";
    /// <summary>Not decided here: the package is already installed and keeps its own funnel.</summary>
    public const string Skipped = "skipped";
    /// <summary>Did not land; <see cref="BootModuleStep.Error"/> names why.</summary>
    public const string Failed = "failed";
}

/// <summary>One phase of a boot, as <see cref="BootProgress"/> recorded it.</summary>
/// <param name="Id">One of <see cref="BootPhaseIds"/> (or a module's own id).</param>
/// <param name="Title">What a person reads, in English; a reader may map <paramref name="Id"/> to its own wording.</param>
public sealed record BootPhase(string Id, string Title)
{
    /// <summary>One of <see cref="BootStepStates"/>.</summary>
    public string State { get; init; } = BootStepStates.Pending;
    /// <summary>When the phase started.</summary>
    public DateTimeOffset? StartedAt { get; init; }
    /// <summary>When the phase ended.</summary>
    public DateTimeOffset? EndedAt { get; init; }
    /// <summary>Units finished so far, for a counted phase.</summary>
    public int? Done { get; init; }
    /// <summary>Units in the phase, for a counted phase.</summary>
    public int? Total { get; init; }
    /// <summary>Units that failed so far.</summary>
    public int? Failed { get; init; }
    /// <summary>How many units run at once.</summary>
    public int? Concurrency { get; init; }
    /// <summary>A sentence on what the phase is doing or what went wrong.</summary>
    public string? Detail { get; init; }
}

/// <summary>One module of the module phase.</summary>
/// <param name="Package">The package id.</param>
/// <param name="Module">The module's entry-assembly name.</param>
public sealed record BootModuleStep(string Package, string Module)
{
    /// <summary>The version the registry served, once known.</summary>
    public string? Version { get; init; }
    /// <summary>One of <see cref="BootModuleStates"/>.</summary>
    public string State { get; init; } = BootModuleStates.Queued;
    /// <summary>The dependency level the module lands in (0 = no dependency among the selection).</summary>
    public int Level { get; init; }
    /// <summary>When its slot started.</summary>
    public DateTimeOffset? StartedAt { get; init; }
    /// <summary>When it was decided.</summary>
    public DateTimeOffset? EndedAt { get; init; }
    /// <summary>The bundle's size, once downloaded.</summary>
    public long? Bytes { get; init; }
    /// <summary>How long the download took, request to last byte.</summary>
    public double? DownloadSeconds { get; init; }
    /// <summary>Why it did not land.</summary>
    public string? Error { get; init; }
}

/// <summary>
/// How the process a <see cref="BootProgressSnapshot"/> describes is running and how it ended. Written
/// only by a process that can say goodbye (<see cref="BootProgress.Arm"/>): a record without it — one an
/// older build wrote, or a host that never armed — says nothing about how that process ended.
/// </summary>
/// <param name="Build">The platform build the process runs.</param>
/// <param name="ProcessId">Its process id on its host.</param>
public sealed record BootRun(string Build, int ProcessId)
{
    /// <summary>When the process was told to stop, or exited in order. Null while it runs — and for ever
    /// when it died: that absence is the evidence.</summary>
    public DateTimeOffset? StoppedAt { get; init; }
    /// <summary>When an unhandled exception ended it, when it could still say so.</summary>
    public DateTimeOffset? FaultedAt { get; init; }
    /// <summary>The TYPE of that exception — never its message or stack.</summary>
    public string? ExceptionType { get; init; }

    /// <summary>Whether the container was at its memory limit at the last reading. An end nobody announced
    /// while this is <c>true</c> is what the kernel's out-of-memory kill looks like from inside.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AtMemoryLimit { get; init; }
}

/// <summary>What an <see cref="UncleanEnd"/> without an exception is put down to. Open vocabulary.</summary>
public static class UncleanEndCauses
{
    /// <summary>The container was at its memory limit when the process was last heard of.</summary>
    public const string ContainerMemoryLimit = "container-memory-limit";
}

/// <summary>
/// The processes of this host that ended without a clean shutdown, folded per exception type and cause: one
/// entry however often the host restarts (MeshWeaver#9928).
/// </summary>
/// <param name="ExceptionType">The unhandled exception's type, or null when the process could not say.</param>
/// <param name="Build">The build that ended this way most recently.</param>
/// <param name="Count">How many ended this way on this host.</param>
/// <param name="FirstAt">The first one: when it faulted, else when the process after it started.</param>
/// <param name="LastAt">The latest one, on the same terms.</param>
public sealed record UncleanEnd(string? ExceptionType, string Build, long Count, DateTimeOffset FirstAt, DateTimeOffset LastAt)
{
    /// <summary>The <see cref="Count"/> a registry last accepted.</summary>
    public long ReportedCount { get; init; }

    /// <summary>One of <see cref="UncleanEndCauses"/>, or null when the record cannot say. Never set beside an
    /// <see cref="ExceptionType"/>: that names the cause itself.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Cause { get; init; }
}

/// <summary>
/// What <see cref="BootProgress"/> holds: the facts of THIS process's boot, plus the boot of the
/// same host before it (the process a restart-as-activation replaced), so a reader can say why the
/// portal restarted and what that boot spent its time on.
/// </summary>
public sealed record BootProgressSnapshot
{
    /// <summary>The contract version of this document.</summary>
    public int Schema { get; init; } = 1;
    /// <summary>The host (pod) name — a restart keeps it, a roll does not.</summary>
    public string? Host { get; init; }
    /// <summary>When this process started.</summary>
    public DateTimeOffset ProcessStartedAt { get; init; }
    /// <summary>The phases, in boot order.</summary>
    public ImmutableList<BootPhase> Phases { get; init; } = [];
    /// <summary>The module phase's modules, in landing order.</summary>
    public ImmutableList<BootModuleStep> Modules { get; init; } = [];
    /// <summary>Every error the boot named, newest last (bounded).</summary>
    public ImmutableList<string> Errors { get; init; } = [];
    /// <summary>The previous boot of the same host, or null.</summary>
    public BootProgressSnapshot? PreviousBoot { get; init; }
    /// <summary>How this process runs and ended; null when it never armed (<see cref="BootProgress.Arm"/>).</summary>
    public BootRun? Run { get; init; }
    /// <summary>The unclean ends of this host's processes, carried from boot to boot (bounded).</summary>
    public ImmutableList<UncleanEnd>? UncleanEnds { get; init; }

    /// <summary>The phase with <paramref name="id"/>, or null.</summary>
    public BootPhase? Phase(string id) => Phases.FirstOrDefault(p => p.Id == id);
}

/// <summary>One readiness check as the report shows it.</summary>
/// <param name="Name">The check's registration name.</param>
/// <param name="Status">Healthy, Degraded or Unhealthy.</param>
/// <param name="Description">The check's own words.</param>
public sealed record BootCheck(string Name, string Status, string? Description);

/// <summary>A phase as the report shows it: the recorded facts plus what is DERIVED at read time.</summary>
public sealed record BootPhaseReport
{
    /// <summary>The phase id.</summary>
    public required string Id { get; init; }
    /// <summary>The phase title.</summary>
    public required string Title { get; init; }
    /// <summary>The phase state.</summary>
    public required string State { get; init; }
    /// <summary>When it started.</summary>
    public DateTimeOffset? StartedAt { get; init; }
    /// <summary>When it ended.</summary>
    public DateTimeOffset? EndedAt { get; init; }
    /// <summary>Seconds spent — to its end, or to now while it runs.</summary>
    public double? Seconds { get; init; }
    /// <summary>Units done.</summary>
    public int? Done { get; init; }
    /// <summary>Units in all.</summary>
    public int? Total { get; init; }
    /// <summary>Units failed.</summary>
    public int? Failed { get; init; }
    /// <summary>Units at once.</summary>
    public int? Concurrency { get; init; }
    /// <summary>Seconds left at the measured rate, or null when no rate is measured yet.</summary>
    public double? EtaSeconds { get; init; }
    /// <summary>The phase's sentence.</summary>
    public string? Detail { get; init; }
}

/// <summary>
/// 🚨 THE boot progress document — served at <c>/_boot/progress</c> by the portal, read by the
/// boot page while the portal is not ready and by <c>memex-local</c> in the terminal. ONE renderer
/// (<see cref="From"/>) so the two readers cannot disagree about a fact or an estimate.
/// </summary>
public sealed record BootProgressReport
{
    /// <summary>The contract version.</summary>
    public int Schema { get; init; } = 1;
    /// <summary>When the report was made.</summary>
    public DateTimeOffset Now { get; init; }
    /// <summary>When this process started.</summary>
    public DateTimeOffset ProcessStartedAt { get; init; }
    /// <summary>Seconds since this process started.</summary>
    public double UptimeSeconds { get; init; }
    /// <summary>Whether the portal answers its readiness probe.</summary>
    public bool Ready { get; init; }
    /// <summary>The running phase's id, <c>ready</c>, or <c>starting</c> before any phase ran.</summary>
    public required string Phase { get; init; }
    /// <summary>One line: what is happening now.</summary>
    public required string Headline { get; init; }
    /// <summary>Seconds left in the running phase at its measured rate, or null.</summary>
    public double? EtaSeconds { get; init; }
    /// <summary>Every phase, derived values included.</summary>
    public ImmutableList<BootPhaseReport> Phases { get; init; } = [];
    /// <summary>The module phase's modules (dropped once ready: they are boot detail, not state).</summary>
    public ImmutableList<BootModuleStep> Modules { get; init; } = [];
    /// <summary>The readiness checks that are not Healthy, with their own words.</summary>
    public ImmutableList<BootCheck> Checks { get; init; } = [];
    /// <summary>Every error named during this boot.</summary>
    public ImmutableList<string> Errors { get; init; } = [];
    /// <summary>The previous boot of this host, summarised (its phases and counts), or null.</summary>
    public BootProgressReport? PreviousBoot { get; init; }

    /// <summary>The serializer options the endpoint and every test use: camelCase, nulls omitted.</summary>
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// Renders <paramref name="snapshot"/> at <paramref name="now"/>. Pure.
    ///
    /// <para>The ETA of a counted phase is <c>(total − done) × elapsed ÷ done</c> — the phase's
    /// OWN measured throughput, so it already accounts for how many units run at once, and it is
    /// null until one unit has finished (a guess before the first measurement is not an ETA).</para>
    /// </summary>
    /// <param name="snapshot">The recorded facts.</param>
    /// <param name="now">The reading's instant.</param>
    /// <param name="ready">Whether the readiness probe answers healthy.</param>
    /// <param name="checks">The readiness checks that are not Healthy.</param>
    public static BootProgressReport From(
        BootProgressSnapshot snapshot, DateTimeOffset now, bool ready, IReadOnlyList<BootCheck>? checks = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var phases = snapshot.Phases.Select(p => PhaseAt(p, now)).ToImmutableList();
        var running = phases.LastOrDefault(p => p.State == BootStepStates.Running);
        var phase = ready ? "ready" : running?.Id ?? phases.LastOrDefault(p => p.State != BootStepStates.Pending)?.Id ?? "starting";
        return new BootProgressReport
        {
            Schema = snapshot.Schema,
            Now = now,
            ProcessStartedAt = snapshot.ProcessStartedAt,
            UptimeSeconds = Seconds(snapshot.ProcessStartedAt, now),
            Ready = ready,
            Phase = phase,
            Headline = HeadlineOf(snapshot, running, ready, checks),
            EtaSeconds = ready ? null : running?.EtaSeconds,
            Phases = phases,
            Modules = ready ? [] : snapshot.Modules,
            Checks = (checks ?? []).ToImmutableList(),
            Errors = snapshot.Errors,
            PreviousBoot = snapshot.PreviousBoot is { } previous
                ? From(previous with { PreviousBoot = null }, Last(previous) ?? previous.ProcessStartedAt, ready: false) with
                {
                    Modules = [],
                    Headline = PreviousHeadline(previous),
                }
                : null,
        };
    }

    private static BootPhaseReport PhaseAt(BootPhase p, DateTimeOffset now)
    {
        var end = p.EndedAt ?? (p.State == BootStepStates.Running ? now : (DateTimeOffset?)null);
        var seconds = p.StartedAt is { } s && end is { } e ? Seconds(s, e) : (double?)null;
        double? eta = null;
        if (p.State == BootStepStates.Running && p.Done is > 0 && p.Total is { } total && seconds is > 0)
            eta = Math.Round(Math.Max(0, total - p.Done.Value) * seconds.Value / p.Done.Value, 1);
        return new BootPhaseReport
        {
            Id = p.Id, Title = p.Title, State = p.State, StartedAt = p.StartedAt, EndedAt = p.EndedAt,
            Seconds = seconds, Done = p.Done, Total = p.Total, Failed = p.Failed,
            Concurrency = p.Concurrency, EtaSeconds = eta, Detail = p.Detail,
        };
    }

    private static string HeadlineOf(
        BootProgressSnapshot snapshot, BootPhaseReport? running, bool ready, IReadOnlyList<BootCheck>? checks)
    {
        if (ready)
            return "Ready";
        if (running is null)
        {
            var waiting = (checks ?? []).Select(c => c.Name).ToList();
            return waiting.Count > 0
                ? $"Waiting for readiness: {string.Join(", ", waiting)}"
                : "Starting";
        }
        var counted = running.Total is { } total ? $" — {running.Done ?? 0} of {total}" : "";
        if (running.Id == BootPhaseIds.Modules)
        {
            var now = snapshot.Modules.Where(m => m.State == BootModuleStates.Running)
                .Select(m => m.Version is { } v ? $"{m.Package} {v}" : m.Package).ToList();
            if (now.Count > 0)
                counted += $" ({string.Join(", ", now)})";
        }
        return running.Title + counted;
    }

    private static string PreviousHeadline(BootProgressSnapshot previous)
    {
        var landed = previous.Modules.Count(m => m.State == BootModuleStates.Landed);
        var activate = previous.Phase(BootPhaseIds.Activate);
        return activate is { State: BootStepStates.Running or BootStepStates.Done }
            ? $"Restarted to activate {landed} landed module(s)"
            : "Previous start of this portal";
    }

    private static DateTimeOffset? Last(BootProgressSnapshot s) =>
        s.Phases.Select(p => p.EndedAt ?? p.StartedAt).Where(t => t is not null).Max();

    private static double Seconds(DateTimeOffset from, DateTimeOffset to) =>
        Math.Round(Math.Max(0, (to - from).TotalSeconds), 1);
}

/// <summary>
/// 🚨 <b>The ONE recorder of a portal's boot progress</b> — what the person waiting on a fresh
/// instance sees, on the boot page and in the <c>memex-local</c> terminal alike. The maintainer,
/// 2026-11-09, watching a fresh Mac instance land its registry modules one at a time behind a
/// spinner: <i>"can we bring better progress bar?"</i>.
///
/// <para><b>Facts, not a second implementation.</b> The code that does the work records it here —
/// the default install's phases (<c>MeshWeaver.PluginCatalog.InstanceAutoRegistrationService</c>), each module's
/// download (<c>MeshWeaver.PluginCatalog.PluginBundleClient</c>) — and every reader renders the same snapshot through
/// <see cref="BootProgressReport.From"/>. Nothing parses a log line.</para>
///
/// <para><b>Survives the activation restart.</b> A fresh instance lands its modules and then
/// restarts to load them; the snapshot is written (sampled, best effort) to
/// <c>{Modules:Root}/boot/{host}.json</c> on the file-system pool, and the next process of the same
/// host reads it back as <see cref="BootProgressSnapshot.PreviousBoot"/> — so the page can say
/// "restarted to activate 48 modules" instead of starting its story over. Without a configured
/// module root nothing is written (the default root is the read-only app directory).</para>
///
/// <para><b>Says how the previous process ended.</b> A process out of memory cannot report its own
/// death, so the NEXT one does (MeshWeaver#9928): an armed process (<see cref="Arm"/>) stamps the same
/// record when it is told to stop, and a record that was armed and never stamped is a process that
/// died. Read back, it is folded into <see cref="BootProgressSnapshot.UncleanEnds"/>, which survives a
/// crash loop and so counts it. No dump, no log line and no message is ever read or recorded.</para>
///
/// <para>Lock-free: the state is an immutable snapshot swapped with
/// <see cref="ImmutableInterlocked.Update{T}(ref T, Func{T, T})"/>; no gate, no lock.</para>
/// </summary>
public sealed class BootProgress : IDisposable
{
    /// <summary>The number of errors kept, newest last.</summary>
    public const int MaxErrors = 50;

    /// <summary>How often the snapshot is written to the volume while it changes.</summary>
    public static readonly TimeSpan PersistInterval = TimeSpan.FromSeconds(2);

    /// <summary>How long the armed process waits between two readings of its container's memory.</summary>
    internal static readonly TimeSpan MemoryInterval = TimeSpan.FromSeconds(2);

    /// <summary>How long the process stays quiet about its memory limit after it warned. A container hovering at
    /// the mark crosses it every few readings, and the record follows each crossing without a word.</summary>
    internal static readonly TimeSpan MemoryWarningInterval = TimeSpan.FromHours(1);

    private BootProgressSnapshot state;
    private readonly ISubject<Unit> changed = Subject.Synchronize(new Subject<Unit>());
    private readonly IDisposable persistence;
    private readonly TimeProvider clock;
    private readonly ILogger? logger;
    private readonly string? recordDirectory;
    private readonly IIoPool? pool;
    private readonly Func<bool?> atMemoryLimit;
    private readonly System.Reactive.Disposables.SerialDisposable memoryWatch = new();
    private readonly AsyncSubject<ImmutableList<UncleanEnd>> uncleanEnds = new();
    private volatile bool previousRead;
    private DateTimeOffset? memoryWarnedAt; // readings come one at a time

    /// <summary>The most exception types <see cref="BootProgressSnapshot.UncleanEnds"/> keeps, latest first.</summary>
    public const int MaxUncleanEnds = 8;

    /// <summary>A recorder that persists nothing (tests, and a host without a module root).</summary>
    public BootProgress() : this(directory: null, pool: null, logger: null) { }

    /// <summary>The recorder.</summary>
    /// <param name="directory">Where the snapshot is persisted, or null to persist nothing.</param>
    /// <param name="pool">The file-system pool the writes and the previous-boot read run on.</param>
    /// <param name="logger">Diagnostics.</param>
    /// <param name="clock">The clock; <see cref="TimeProvider.System"/> by default.</param>
    /// <param name="host">The host name; <see cref="Environment.MachineName"/> by default.</param>
    /// <param name="processStartedAt">This process's start; the OS's answer by default.</param>
    public BootProgress(
        string? directory, IIoPool? pool, ILogger? logger, TimeProvider? clock = null, string? host = null,
        DateTimeOffset? processStartedAt = null)
        : this(directory, pool, logger, clock, host, processStartedAt, machineStartedAt: null) { }

    /// <summary>The recorder, with the machine's own start and the memory reading injected (tests).</summary>
    internal BootProgress(
        string? directory, IIoPool? pool, ILogger? logger, TimeProvider? clock, string? host,
        DateTimeOffset? processStartedAt, DateTimeOffset? machineStartedAt, Func<bool?>? atMemoryLimit = null)
    {
        this.atMemoryLimit = atMemoryLimit ?? (static () => ContainerMemory.IsAtLimit());
        this.clock = clock ?? TimeProvider.System;
        this.logger = logger;
        var name = host ?? Environment.MachineName;
        state = new BootProgressSnapshot
        {
            Host = name,
            ProcessStartedAt = processStartedAt ?? ProcessStart(this.clock),
        };
        if (directory is null || pool is null)
        {
            persistence = System.Reactive.Disposables.Disposable.Empty;
            uncleanEnds.OnNext([]);
            uncleanEnds.OnCompleted();
            return;
        }
        recordDirectory = directory;
        this.pool = pool;
        var file = Path.Combine(directory, FileName(name));
        var machineStart = machineStartedAt ?? this.clock.GetUtcNow() - TimeSpan.FromMilliseconds(Environment.TickCount64);
        var previous = pool.InvokeBlocking(ct => ReadPrevious(file, ct))
            .Catch((Exception ex) =>
            {
                logger?.LogInformation("[BootProgress] the previous boot record {File} could not be read: {Cause}", file, ex.Message);
                return Observable.Return<BootProgressSnapshot?>(null);
            })
            .Do(prev =>
            {
                if (prev is not null)
                {
                    var ends = CarryForward(prev, state.ProcessStartedAt, machineStart, IsStillRunning);
                    Update(s => s with
                    {
                        PreviousBoot = prev with { PreviousBoot = null, UncleanEnds = null },
                        UncleanEnds = ends.IsEmpty ? null : ends,
                    });
                }
                previousRead = true;
                uncleanEnds.OnNext(Current.UncleanEnds ?? []);
                uncleanEnds.OnCompleted();
            });
        // Sampled, one write at a time (Concat), every write absorbed: a volume that refuses a write
        // costs the next reader the restart story, never the boot.
        persistence = previous.Select(_ => Unit.Default)
            // StartWith: a change made while the previous record was being read is not lost —
            // the first sampled write carries whatever the snapshot holds by then.
            .Concat(changed.StartWithInline(Unit.Default).Sample(PersistInterval)
                .Select(_ => pool.InvokeBlocking(ct => Write(directory, file, ".tmp", ct))
                    .Catch((Exception ex) =>
                    {
                        logger?.LogInformation("[BootProgress] could not write {File}: {Cause}", file, ex.Message);
                        return Observable.Return(Unit.Default);
                    }))
                .Concat())
            .Subscribe(_ => { }, ex => logger?.LogWarning(ex, "[BootProgress] persistence stopped"));
    }

    /// <summary>The current snapshot.</summary>
    public BootProgressSnapshot Current => Volatile.Read(ref state);

    /// <summary>Emits on every change (not the value — read <see cref="Current"/>).</summary>
    public IObservable<Unit> Changed => changed.AsObservable();

    /// <summary>The clock this recorder stamps with.</summary>
    public TimeProvider Clock => clock;

    /// <summary>Starts (or restarts) a phase; the phases after it in a new pass are reset.</summary>
    public void PhaseStarted(string id, string title, string? detail = null, int? total = null, int? concurrency = null) =>
        Update(s => s with
        {
            Phases = Upsert(s.Phases, new BootPhase(id, title)
            {
                State = BootStepStates.Running,
                StartedAt = clock.GetUtcNow(),
                Detail = detail,
                Total = total,
                Done = total is null ? null : 0,
                Failed = total is null ? null : 0,
                Concurrency = concurrency,
            }),
        });

    /// <summary>Counts one unit of a running phase as done (and failed, when <paramref name="failed"/>).</summary>
    public void PhaseStep(string id, bool failed = false) =>
        Update(s => s with
        {
            Phases = s.Phases.Select(p => p.Id != id ? p : p with
            {
                Done = (p.Done ?? 0) + 1,
                Failed = (p.Failed ?? 0) + (failed ? 1 : 0),
            }).ToImmutableList(),
        });

    /// <summary>Takes back one failed unit of a phase that is about to RETRY it, so the retry's own
    /// step is not counted twice.</summary>
    public void PhaseRetrying(string id) =>
        Update(s => s with
        {
            Phases = s.Phases.Select(p => p.Id != id ? p : p with
            {
                Done = Math.Max(0, (p.Done ?? 0) - 1),
                Failed = Math.Max(0, (p.Failed ?? 0) - 1),
            }).ToImmutableList(),
        });

    /// <summary>Ends a phase in <paramref name="stateValue"/> (one of <see cref="BootStepStates"/>).</summary>
    public void PhaseEnded(string id, string stateValue, string? detail = null) =>
        Update(s => s with
        {
            Phases = s.Phases.Any(p => p.Id == id)
                ? s.Phases.Select(p => p.Id != id ? p : p with
                {
                    State = stateValue,
                    EndedAt = clock.GetUtcNow(),
                    Detail = detail ?? p.Detail,
                }).ToImmutableList()
                : s.Phases.Add(new BootPhase(id, id) { State = stateValue, StartedAt = clock.GetUtcNow(), EndedAt = clock.GetUtcNow(), Detail = detail }),
        });

    /// <summary>Lists the module phase's modules, all queued — replacing the last pass's list.</summary>
    public void ModulesPlanned(IEnumerable<BootModuleStep> modules) =>
        Update(s => s with { Modules = modules.ToImmutableList() });

    /// <summary>A module's slot started.</summary>
    public void ModuleStarted(string package) =>
        UpdateModule(package, m => m with { State = BootModuleStates.Running, StartedAt = clock.GetUtcNow() });

    /// <summary>A bundle download finished — recorded on the module of <paramref name="package"/> if it is listed.</summary>
    public void BundleDownloaded(string package, string version, long bytes, TimeSpan elapsed) =>
        UpdateModule(package, m => m with
        {
            Version = m.Version ?? version,
            Bytes = bytes,
            DownloadSeconds = Math.Round(elapsed.TotalSeconds, 1),
        });

    /// <summary>A module was decided.</summary>
    /// <param name="package">Its package.</param>
    /// <param name="stateValue">One of <see cref="BootModuleStates"/>.</param>
    /// <param name="version">The version decided, when known.</param>
    /// <param name="error">Why it did not land.</param>
    public void ModuleEnded(string package, string stateValue, string? version = null, string? error = null)
    {
        UpdateModule(package, m => m with
        {
            State = stateValue,
            Version = version ?? m.Version,
            EndedAt = clock.GetUtcNow(),
            Error = error,
        });
        if (error is not null && stateValue == BootModuleStates.Failed)
            Error($"{package}: {error}");
    }

    /// <summary>Ends every module still queued or running as failed with <paramref name="reason"/> —
    /// for a phase that faulted and will not decide them, so no row stays "running" for ever.</summary>
    public void ModulesAbandoned(string reason) =>
        Update(s => s with
        {
            Modules = s.Modules.Select(m => m.State is BootModuleStates.Queued or BootModuleStates.Running
                ? m with { State = BootModuleStates.Failed, EndedAt = clock.GetUtcNow(), Error = reason }
                : m).ToImmutableList(),
        });

    /// <summary>Names an error of this boot.</summary>
    public void Error(string message) =>
        Update(s => s with
        {
            Errors = (s.Errors.Count >= MaxErrors ? s.Errors.RemoveAt(0) : s.Errors).Add(message),
        });

    /// <summary>
    /// The unclean ends known once the previous record was read: one emission, then completion. Empty when
    /// there is no record, when it could not be read, and when nothing is persisted.
    /// </summary>
    public IObservable<ImmutableList<UncleanEnd>> UncleanEnds => uncleanEnds.AsObservable();

    /// <summary>
    /// States that this process will say how it ends, so its silence means it died. Call it only once
    /// <see cref="Stopping"/> and <see cref="Faulted"/> are wired: an armed process that is stopped without
    /// stamping its record reads as a crash.
    /// </summary>
    /// <param name="build">The platform build this process runs.</param>
    public void Arm(string build)
    {
        Update(s => s with { Run = new BootRun(build, Environment.ProcessId) });
        if (pool is null)
            return;
        // One reading at a time, and the next one only MemoryInterval after the last ended: a process short of
        // memory is slow, and readings must not queue up behind it. Written only when the answer CHANGES.
        memoryWatch.Disposable = Observable
            .Timer(MemoryInterval, System.Reactive.Concurrency.TaskPoolScheduler.Default)
            .Select(_ => pool.InvokeBlocking(ct =>
            {
                ct.ThrowIfCancellationRequested();
                return atMemoryLimit();
            }))
            .Concat()
            .Repeat()
            // No limit to read here, now or later: a control group's limit does not appear under a running process.
            // A later reading that fails says nothing, so the last answer stands and the watch goes on.
            .TakeWhile((reading, index) => index > 0 || reading is not null)
            .Where(reading => reading is not null)
            .Subscribe(
                reading => MemoryRead(reading is true),
                ex => logger?.LogInformation("[BootProgress] the container's memory is not watched: {Cause}", ex.Message));
    }

    internal void MemoryRead(bool atLimit)
    {
        if (Current.Run is not { StoppedAt: null, FaultedAt: null } run || run.AtMemoryLimit == atLimit)
            return;
        Update(s => s.Run is { StoppedAt: null, FaultedAt: null } live
            ? s with { Run = live with { AtMemoryLimit = atLimit } }
            : s);
        var now = clock.GetUtcNow();
        if (!atLimit || now - memoryWarnedAt < MemoryWarningInterval)
            return;
        memoryWarnedAt = now;
        logger?.LogWarning("[BootProgress] the container is at its memory limit; the kernel ends this process without notice when it goes over. Said at most once per {Interval}.", MemoryWarningInterval);
    }

    /// <summary>
    /// Stamps the record: this process was told to stop, or is exiting in order. Written before it returns,
    /// on the calling thread — the pool's next sampled write may never come in a process that is leaving.
    /// Never throws. Does nothing for a process that never armed or that already faulted.
    /// </summary>
    public void Stopping() =>
        End(run => run.StoppedAt is null ? run with { StoppedAt = clock.GetUtcNow() } : run);

    /// <summary>
    /// Stamps the record with the TYPE of the unhandled exception that is ending this process. Best effort
    /// and on the calling thread, like <see cref="Stopping"/>: a process too short of memory to write it
    /// leaves the record armed, which the next one reads as an end with an unknown exception.
    /// </summary>
    /// <param name="exception">The unhandled exception, when it is one.</param>
    public void Faulted(Exception? exception) =>
        End(run => run.StoppedAt is null
            ? run with { FaultedAt = clock.GetUtcNow(), ExceptionType = TypeNameOf(exception) }
            : run);

    /// <summary>Records that a registry accepted <paramref name="count"/> ends of <paramref name="exceptionType"/>,
    /// so the next boot does not report the same ones again.</summary>
    /// <remarks>For ends without a <see cref="UncleanEnd.Cause"/>. Only the type and the count are read.</remarks>
    public void UncleanEndsReported(string? exceptionType, long count) =>
        UncleanEndsReported(new UncleanEnd(exceptionType, "", count, default, default));

    /// <summary>Records that a registry accepted <paramref name="reported"/>, so the next boot does not report
    /// the same ends again.</summary>
    /// <param name="reported">What was reported, with the count that was accepted.</param>
    public void UncleanEndsReported(UncleanEnd reported)
    {
        var count = reported.Count;
        Update(s => s with
        {
            UncleanEnds = s.UncleanEnds?
                .Select(e => e.ExceptionType == reported.ExceptionType && e.Cause == reported.Cause ? e with { ReportedCount = Math.Max(e.ReportedCount, count) } : e)
                .ToImmutableList(),
        });
    }

    private void End(Func<BootRun, BootRun> stamp)
    {
        try
        {
            if (Current.Run is not { FaultedAt: null })
                return;
            Update(s => s.Run is { FaultedAt: null } run ? s with { Run = stamp(run) } : s);
            // Before the previous record was read the file still holds IT; overwriting it now would lose
            // how that process ended. Left alone, the next boot reads it instead.
            if (recordDirectory is null || !previousRead)
                return;
            // Its own temp name: a sampled write may be in flight on the pool.
            Write(recordDirectory, Path.Combine(recordDirectory, FileName(Current.Host ?? "")), ".end.tmp", CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The process is ending, and nothing this record could say is worth ending it differently.
            try { logger?.LogInformation("[BootProgress] could not record how this process ends: {Cause}", ex.GetType().Name); }
            catch (Exception) { /* a logging pipeline already torn down, or no memory left to log with */ }
        }
    }

    /// <summary>
    /// The unclean ends <paramref name="previous"/> carried, plus its own when it ended without a clean
    /// shutdown. Pure. 🚨 Counts only what is certain — an end is NOT counted when that process
    /// never armed (an older build's record), stamped its stop (every planned exit, rollout and
    /// scale-down), is still running (two processes of one host), or was taken down with the machine
    /// (<paramref name="machineStartedAt"/> is later than its start): none of those is a crash.
    /// </summary>
    internal static ImmutableList<UncleanEnd> CarryForward(
        BootProgressSnapshot previous, DateTimeOffset startedAt, DateTimeOffset machineStartedAt,
        Func<BootRun, DateTimeOffset, bool> stillRunning)
    {
        var ends = previous.UncleanEnds ?? [];
        if (previous.Run is not { StoppedAt: null } run
            || run.FaultedAt is null && (machineStartedAt > previous.ProcessStartedAt || stillRunning(run, previous.ProcessStartedAt)))
            return ends;
        var at = run.FaultedAt ?? startedAt;
        var cause = run is { FaultedAt: null, AtMemoryLimit: true } ? UncleanEndCauses.ContainerMemoryLimit : null;
        bool SameWay(UncleanEnd e) => e.ExceptionType == run.ExceptionType && e.Cause == cause;
        var known = ends.FirstOrDefault(SameWay);
        var folded = known is null
            ? new UncleanEnd(run.ExceptionType, run.Build, 1, at, at) { Cause = cause }
            : known with { Build = run.Build, Count = known.Count + 1, LastAt = at > known.LastAt ? at : known.LastAt };
        return ends.RemoveAll(SameWay)
            .Insert(0, folded)
            .Take(MaxUncleanEnds)
            .ToImmutableList();
    }

    private static bool IsStillRunning(BootRun run, DateTimeOffset startedAt)
    {
        try
        {
            using var process = Process.GetProcessById(run.ProcessId);
            // The id alone proves nothing: a container's process is id 1 in every run.
            return (process.StartTime.ToUniversalTime() - startedAt.UtcDateTime).Duration() < TimeSpan.FromSeconds(2);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException
                                       or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>The exception's type name without the assembly-qualified arguments of a generic one.</summary>
    private static string? TypeNameOf(Exception? exception) => exception?.GetType().FullName?.Split('[')[0];

    /// <inheritdoc />
    public void Dispose()
    {
        memoryWatch.Dispose();
        persistence.Dispose();
    }

    private void UpdateModule(string package, Func<BootModuleStep, BootModuleStep> change) =>
        Update(s => s.Modules.Any(m => string.Equals(m.Package, package, StringComparison.OrdinalIgnoreCase))
            ? s with
            {
                Modules = s.Modules
                    .Select(m => string.Equals(m.Package, package, StringComparison.OrdinalIgnoreCase) ? change(m) : m)
                    .ToImmutableList(),
            }
            : s);

    private void Update(Func<BootProgressSnapshot, BootProgressSnapshot> change)
    {
        ImmutableInterlocked.Update(ref state, change);
        changed.OnNext(Unit.Default);
    }

    private static ImmutableList<BootPhase> Upsert(ImmutableList<BootPhase> phases, BootPhase phase)
    {
        var index = phases.FindIndex(p => p.Id == phase.Id);
        return index < 0 ? phases.Add(phase) : phases.SetItem(index, phase);
    }

    /// <summary>The snapshot's file name for <paramref name="host"/> — characters a file name cannot carry become '_'. Pure.</summary>
    internal static string FileName(string host) =>
        new string(host.Select(c => char.IsLetterOrDigit(c) || c is '-' or '.' ? c : '_').ToArray()) + ".json";

    private static BootProgressSnapshot? ReadPrevious(string file, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(file))
            return null;
        return JsonSerializer.Deserialize<BootProgressSnapshot>(File.ReadAllText(file), BootProgressReport.JsonOptions);
    }

    private Unit Write(string directory, string file, string tempSuffix, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        BootProgressSnapshot snapshot;
        do
        {
            snapshot = Current;
            // Atomic: a reader (the next boot) sees the old file or the new one, never half of one.
            var temp = file + tempSuffix;
            File.WriteAllText(temp, JsonSerializer.Serialize(snapshot with { PreviousBoot = null }, BootProgressReport.JsonOptions));
            File.Move(temp, file, overwrite: true);
            // A sampled write that raced the stamp of a leaving process would put the unstamped record
            // back, and a planned stop would read as a crash: write again until the file holds the stamp.
        } while (snapshot.Run != Current.Run);
        return Unit.Default;
    }

    /// <summary>When this process started, by the operating system's own answer.</summary>
    public static DateTimeOffset CurrentProcessStart() => ProcessStart(TimeProvider.System);

    private static DateTimeOffset ProcessStart(TimeProvider clock)
    {
        try
        {
            return new DateTimeOffset(Process.GetCurrentProcess().StartTime.ToUniversalTime(), TimeSpan.Zero);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            return clock.GetUtcNow();
        }
    }
}
