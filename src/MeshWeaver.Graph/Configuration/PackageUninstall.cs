using System.Collections.Immutable;
using System.Reactive.Linq;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace MeshWeaver.Graph.Configuration;

/// <summary>Where a <see cref="PackageUninstallRequest"/> has got to — open string constants.</summary>
public static class PackageUninstallStatus
{
    /// <summary>Written, not yet picked up.</summary>
    public const string Requested = "Requested";

    /// <summary>Phase 1 is running: refusals checked, the preview measured, the module retired,
    /// the package's hubs closed and its install record removed.</summary>
    public const string Uninstalling = "Uninstalling";

    /// <summary>Phase 1 is done: the package is UNINSTALLED and its data RETAINED. The preview says
    /// exactly what phase 2 would destroy; phase 2 runs only once the requester sends
    /// <see cref="PackageUninstallRequest.ConfirmationRequired"/> back.</summary>
    public const string AwaitingConfirmation = "AwaitingConfirmation";

    /// <summary>Confirmed: the partition storage is being dropped.</summary>
    public const string TearingDown = "TearingDown";

    /// <summary>Uninstalled and its partitions torn down.</summary>
    public const string Done = "Done";

    /// <summary>Red, with <see cref="PackageUninstallRequest.Failure"/> naming why.</summary>
    public const string Failed = "Failed";

    /// <summary>Terminal — <see cref="Done"/> or <see cref="Failed"/>. Unknown values are not.</summary>
    public static bool IsTerminal(string? status) =>
        string.Equals(status, Done, StringComparison.Ordinal)
        || string.Equals(status, Failed, StringComparison.Ordinal);
}

/// <summary>
/// "Uninstall package P on this instance" — ONE durable request at
/// <c>Admin/_PackageUninstall/{id}</c> (<c>Doc/Architecture/PackageUninstall</c>), executed in two
/// phases by the instance's executor. Phase 1 (no confirmation) refuses a shared partition or one
/// holding user data, retires the module, closes the package's hubs, removes its install record
/// and blocks every unattended re-install — then measures and records exactly what phase 2 WOULD
/// destroy. Phase 2 — the irreversible drop of the partition storage and its registry record —
/// runs only after the requester sends <see cref="ConfirmationRequired"/> back as
/// <see cref="Confirmation"/>; who confirmed and when is recorded.
/// </summary>
public record PackageUninstallRequest
{
    /// <summary>The node type of a request.</summary>
    public const string NodeType = "PackageUninstall";

    /// <summary>Where requests live.</summary>
    public const string Namespace = "Admin/_PackageUninstall";

    /// <summary>The package id (<c>Plugins/{Package}</c>). Required.</summary>
    public string Package { get; init; } = "";

    /// <summary>Why. Required.</summary>
    public string Reason { get; init; } = "";

    /// <summary>Who asked — the only principal whose confirmation phase 2 accepts.</summary>
    public string? RequestedBy { get; init; }

    /// <summary>When it was asked.</summary>
    public DateTimeOffset RequestedAt { get; init; }

    /// <summary><see cref="PackageUninstallStatus"/>. Executor-owned.</summary>
    public string Status { get; init; } = PackageUninstallStatus.Requested;

    /// <summary>The module the package declared, when it declared one. Executor-owned.</summary>
    public string? Module { get; init; }

    /// <summary>How the module was retired — live, by a restart, or why not. Executor-owned.</summary>
    public string? ModuleOutcome { get; init; }

    /// <summary>The keyed form of <see cref="ModuleOutcome"/> (#9116): what a viewer reads in their own language
    /// (<see cref="RebootText.Localize"/>) — used only while it reproduces <see cref="ModuleOutcome"/>.</summary>
    public RebootText? ModuleOutcomeText { get; init; }

    /// <summary>Whether the module's landed generation is DISABLED on the volume — by this run of
    /// phase 1, or by an earlier one that was interrupted after its removal (a resumed phase 1 counts
    /// an already-disabled entry as done, never as "never landed"). Every replica that loaded the module
    /// still holds it until it restarts. Executor-owned.</summary>
    public bool ModuleDisabled { get; init; }

    /// <summary>
    /// RETIRED — never written any more. A request no longer issues its own restart: the instance's
    /// ONE restart coordinator (<c>PackageRestartCoordinator</c> at
    /// <c>Admin/_PackageUninstall/RestartCoordinator</c>) dispatches one restart for every retirement
    /// that needs one (<c>Doc/Architecture/PackageUninstall</c> → "One restart for every retirement").
    /// Kept only so a request persisted before the coordinator existed still reads correctly: a phase 1
    /// that resumes such a request and finds this stamped never asks for a restart again.
    /// </summary>
    [Obsolete("Retired: the package restart coordinator dispatches the restart. Read only for requests persisted before it; never write it.")]
    public DateTimeOffset? RestartRequestedAt { get; init; }

    /// <summary>Exactly what phase 2 destroys, per partition. Executor-owned.</summary>
    public ImmutableList<PackageUninstallPartition> Partitions { get; init; } = ImmutableList<PackageUninstallPartition>.Empty;

    /// <summary>The exact string the requester must send back as <see cref="Confirmation"/> to run
    /// phase 2 — the partition name(s), comma-separated. Executor-owned.</summary>
    public string? ConfirmationRequired { get; init; }

    /// <summary>The requester's confirmation. Written through <see cref="PackageUninstall.Confirm"/>.</summary>
    public string? Confirmation { get; init; }

    /// <summary>Who confirmed. Written with <see cref="Confirmation"/>.</summary>
    public string? ConfirmedBy { get; init; }

    /// <summary>When it was confirmed.</summary>
    public DateTimeOffset? ConfirmedAt { get; init; }

    /// <summary>When phase 1 reached <see cref="PackageUninstallStatus.AwaitingConfirmation"/> — the
    /// preview a confirmation answers. A confirmation recorded before it is refused by phase 2.</summary>
    public DateTimeOffset? AwaitingConfirmationAt { get; init; }

    /// <summary>Why a confirmation was refused (a mismatch), by name. Executor-owned.</summary>
    public string? ConfirmationRefusal { get; init; }

    /// <summary>Why the request is red, by name. Executor-owned.</summary>
    public string? Failure { get; init; }

    /// <summary>The keyed form of <see cref="Failure"/> (#9116) — used only while it reproduces <see cref="Failure"/>.</summary>
    public RebootText? FailureText { get; init; }

    /// <summary>When it reached a terminal status. Executor-owned.</summary>
    public DateTimeOffset? CompletedAt { get; init; }

    /// <summary>Every step, in order. Executor-owned.</summary>
    public ImmutableList<string> Log { get; init; } = ImmutableList<string>.Empty;

    /// <summary>
    /// The feature flag whose explicit <c>Enabled=false</c> issued this request at boot, or null for
    /// a request a person issued (<c>Doc/Architecture/EnvironmentComposition</c> → "A disabled flag
    /// retires what is installed"). Such a request never blocks a re-install: the flag's exclusion
    /// keeps the package out while the flag stays off, and once the record stops declaring it off
    /// the package's own lanes bring it back — the record is the source of truth either way.
    /// </summary>
    public string? RetiredByFlag { get; init; }

    /// <summary>
    /// Whether every replica must drop the module, not only the process executing the request. Set
    /// for a flag-issued retire. Phase 1 then (a) FAILS the request, keeping the install record, when
    /// the module's landed generation cannot be disabled DURABLY (an unreadable activation record, or
    /// a module loaded here that the store lane never landed, or a host with no landing service to read it), and (b) states its restart on the
    /// instance's ONE restart coordinator (<c>PackageRestartCoordinator</c>) whether or not this
    /// process holds the module, because a sibling replica may: the boot pass enrolled the request
    /// as pending before writing it, phase 1 states it ready once <see cref="ModuleDisabled"/> is
    /// recorded, and the coordinator dispatches ONE restart for the whole batch.
    /// </summary>
    public bool RetireOnEveryReplica { get; init; }

    /// <summary>The flag retire's install identity, shared by every attempt at retiring the same
    /// install (each attempt is its own request). Null for a person's request.</summary>
    public string? RetireKey { get; init; }

    /// <summary>
    /// The installed package whose OWN manifest declares that it supersedes <see cref="Package"/>
    /// (a rename or a merge — <c>Doc/Architecture/PackageSupersession</c>), or null. Written only by
    /// the platform's supersession pass, as System, from the declaration on that package's install
    /// record. Such a request:
    /// <list type="bullet">
    /// <item>also retires a package with NO install record, when its partition root is a package
    /// root (the orphan a consolidation leaves behind) — the module step is skipped, nothing names it;</item>
    /// <item>RUNS the user-data census and refuses by name, touching nothing, when the partition holds
    /// a node a person created — and when another installed package still requires the package;</item>
    /// <item>needs no person's confirmation for phase 2: the released declaration IS the confirmation,
    /// so it proceeds straight to the governed whole-partition teardown and ends <c>Done</c>.</item>
    /// </list>
    /// </summary>
    public string? SupersededBy { get; init; }
}

/// <summary>One partition an uninstall would tear down — measured before anything is destroyed.</summary>
public record PackageUninstallPartition
{
    /// <summary>The partition (first path segment).</summary>
    public string Partition { get; init; } = "";

    /// <summary>Whether a storage provider reports a per-partition store (Postgres: the schema)
    /// for it — null when no provider could say.</summary>
    public bool? StoreExists { get; init; }

    /// <summary>Nodes per table: <c>mesh_nodes</c> for main nodes, the satellite segment
    /// (<c>_Access</c>, <c>_Thread</c>, …) for satellite rows.</summary>
    public ImmutableDictionary<string, int> RowsByTable { get; init; } = ImmutableDictionary<string, int>.Empty;

    /// <summary>Whether the partition carries a sync configuration (<c>{partition}/_GitSync</c>).</summary>
    public bool SyncConfig { get; init; }

    /// <summary>What phase 2 removes that this measurement cannot count, named.</summary>
    public ImmutableList<string> Unmeasured { get; init; } = ImmutableList<string>.Empty;

    /// <summary>Whether phase 2 dropped it. Executor-owned.</summary>
    public bool TornDown { get; init; }

    /// <summary>The running processes that did not confirm, within the budget, that nothing of the partition
    /// is left in their memory — each with why. Until such a process restarts it may still answer readers
    /// with the deleted content. Empty: gone everywhere. <c>null</c>: nobody asked — the store is not
    /// dropped yet, or a build before this field dropped it. Executor-owned.</summary>
    public ImmutableList<string>? UnconfirmedProcesses { get; init; }

    /// <summary>The teardown's own sentence (providers asked, registry record deleted). Executor-owned.</summary>
    public string? TeardownOutcome { get; init; }
}

/// <summary>What <see cref="PackageUninstall.Request"/> / <see cref="PackageUninstall.Confirm"/> answer.</summary>
/// <param name="Path">The request node, or null when refused.</param>
/// <param name="Refusal">Why nothing was written, or null.</param>
public sealed record PackageUninstallTicket(string? Path, string? Refusal)
{
    /// <summary>True when written.</summary>
    public bool Accepted => Path is not null;
}

/// <summary>The writers of a <see cref="PackageUninstallRequest"/>. Callers authorise; these write as System.</summary>
public static class PackageUninstall
{
    /// <summary>Why the request must not be written, or null. Pure.</summary>
    public static string? Validate(PackageUninstallRequest request) => ValidateText(request)?.ToEnglish();

    /// <summary><see cref="Validate"/>, keyed. Pure.</summary>
    /// <param name="request">The request.</param>
    /// <returns>The refusal, or null.</returns>
    public static RebootText? ValidateText(PackageUninstallRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Package))
            return RebootText.Of("uninstall.invalid.noPackage");
        if (request.Package.Trim().Any(c => char.IsWhiteSpace(c) || c is '/' or '\\' or ':' or '@'))
            return RebootText.Of("uninstall.invalid.package", ("package", ActivationRecycle.SanitizeReason(request.Package)));
        if (string.IsNullOrWhiteSpace(request.Reason))
            return RebootText.Of("uninstall.invalid.noReason");
        return null;
    }

    /// <summary>Writes the request as System at <c>Admin/_PackageUninstall/{id}</c> and reads it once
    /// (which activates its executor). Refuses, writing nothing, when invalid or when this mesh has
    /// no executor. Cold; emits once.</summary>
    /// <param name="hub">Any surviving hub of the mesh.</param>
    /// <param name="request">What to uninstall and why.</param>
    public static IObservable<PackageUninstallTicket> Request(IMessageHub hub, PackageUninstallRequest request) =>
        // Null-safe: Validate (in Write) must answer a request with no package, never an NRE here.
        Write(hub, request, $"{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{(request.Package ?? "").Trim()}-{Guid.NewGuid().ToString("N")[..8]}");

    /// <summary>
    /// <see cref="Request(IMessageHub, PackageUninstallRequest)"/> at a request id the CALLER chose —
    /// so that several writers deciding the same thing (every replica's boot pass) collide on ONE
    /// node instead of each opening its own request. The create of an id that already exists faults;
    /// the caller reads the existing request. Cold; emits once.
    /// </summary>
    /// <param name="hub">Any surviving hub of the mesh.</param>
    /// <param name="request">What to uninstall and why.</param>
    /// <param name="requestId">The node id under <see cref="PackageUninstallRequest.Namespace"/>;
    /// reduced to a valid path segment.</param>
    public static IObservable<PackageUninstallTicket> RequestAt(IMessageHub hub, PackageUninstallRequest request, string requestId) =>
        Write(hub, request, requestId);

    /// <summary>The path a request written at <paramref name="requestId"/> lands at. Pure.</summary>
    /// <param name="requestId">The caller-chosen id.</param>
    public static string PathAt(string requestId) =>
        $"{PackageUninstallRequest.Namespace}/{ActivationRecycle.Segment(requestId)}";

    private static IObservable<PackageUninstallTicket> Write(IMessageHub hub, PackageUninstallRequest request, string requestId)
    {
        if (Validate(request) is { } refusal)
            return Observable.Return(new PackageUninstallTicket(null, refusal));
        if (hub.ServiceProvider.FindStaticNode(PackageUninstallRequest.NodeType) is null)
            return Observable.Return(new PackageUninstallTicket(null,
                "this mesh registers no package uninstall executor (the plugin catalog is not installed) — nothing was written"));
        var mesh = hub.ServiceProvider.GetRequiredService<IMeshService>();
        var access = hub.ServiceProvider.GetRequiredService<AccessService>();
        var id = ActivationRecycle.Segment(requestId);
        var path = $"{PackageUninstallRequest.Namespace}/{id}";
        var node = new MeshNode(id, PackageUninstallRequest.Namespace)
        {
            Name = $"Uninstall {request.Package.Trim()}",
            NodeType = PackageUninstallRequest.NodeType,
            Content = request with
            {
                Package = request.Package.Trim(),
                Reason = ActivationRecycle.SanitizeReason(request.Reason),
                RequestedAt = request.RequestedAt == default ? DateTimeOffset.UtcNow : request.RequestedAt,
                Status = PackageUninstallStatus.Requested,
                Confirmation = null,
                ConfirmedBy = null,
                ConfirmedAt = null,
            },
        };
        var ticket = new PackageUninstallTicket(path, null);
        return access.RunAsSystem(() => mesh.CreateNode(node).Take(1))
            .SelectMany(_ => access.RunAsSystem(() => hub.GetMeshNodeStream(path).Take(1).Timeout(ActivationRecycle.ReadBudget))
                .Select(_ => ticket)
                .Catch((Exception _) => Observable.Return(ticket)))
            .Take(1);
    }

    /// <summary>
    /// Records a confirmation for phase 2, as System, with who and when — only while the request
    /// AWAITS one (a confirmation sent before the preview exists is refused here, writing nothing).
    /// The CALLER checks that <paramref name="confirmedBy"/> is a platform admin. The EXECUTOR is
    /// the authority on everything else and refuses by name: a string that is not
    /// <see cref="PackageUninstallRequest.ConfirmationRequired"/>, a confirmer who is not the
    /// request's <see cref="PackageUninstallRequest.RequestedBy"/> (or a request that names none),
    /// and a confirmation recorded before <see cref="PackageUninstallRequest.AwaitingConfirmationAt"/>.
    /// Cold; emits once.
    /// </summary>
    /// <param name="hub">Any surviving hub of the mesh.</param>
    /// <param name="path">The request node.</param>
    /// <param name="confirmation">What the requester typed.</param>
    /// <param name="confirmedBy">Who confirmed.</param>
    public static IObservable<PackageUninstallTicket> Confirm(IMessageHub hub, string path, string confirmation, string? confirmedBy)
    {
        if (string.IsNullOrWhiteSpace(path) || !path.StartsWith(PackageUninstallRequest.Namespace + "/", StringComparison.OrdinalIgnoreCase))
            return Observable.Return(new PackageUninstallTicket(null, $"'{path}' is not a package uninstall request"));
        var access = hub.ServiceProvider.GetRequiredService<AccessService>();
        return access.RunAsSystem(() => hub.GetMeshNodeStream(path).Take(1).Timeout(ActivationRecycle.ReadBudget))
            .Select(node => node.ContentAs<PackageUninstallRequest>(hub.JsonSerializerOptions))
            .SelectMany(current => current is { Status: PackageUninstallStatus.AwaitingConfirmation }
                ? access.RunAsSystem(() => hub.GetMeshNodeStream(path)
                        .Update<PackageUninstallRequest>(latest => latest with
                        {
                            Confirmation = confirmation ?? "",
                            ConfirmedBy = confirmedBy,
                            ConfirmedAt = DateTimeOffset.UtcNow,
                            ConfirmationRefusal = null,
                        }))
                    .Take(1)
                    .Select(_ => new PackageUninstallTicket(path, null))
                : Observable.Return(new PackageUninstallTicket(null,
                    $"'{path}' does not await a confirmation (status '{current?.Status ?? "unreadable"}') — confirm only after phase 1 "
                    + "has answered its preview; nothing was recorded")))
            .Catch((Exception ex) => Observable.Return(new PackageUninstallTicket(null, $"the confirmation could not be recorded: {ex.Message}")));
    }
}
