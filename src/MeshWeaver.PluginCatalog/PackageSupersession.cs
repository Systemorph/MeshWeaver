using System.Collections.Immutable;
using System.Reactive.Linq;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// 🚨 <b>A renamed or merged package retires what it replaces — because it SAYS so</b>
/// (<c>Doc/Architecture/PackageSupersession</c>, policy <c>declared-not-derived</c>).
///
/// <para>A package that replaces others declares them in its root's <c>supersedes</c> array
/// (<see cref="PackageManifest.Supersedes"/>). That declaration is shipped by pull request and
/// released with the package, so it is a governed instruction, not a person's standing right: on
/// every instance where the superseding package is installed, this pass writes ONE package-uninstall
/// request per superseded package that is still here (<see cref="PackageUninstallRequest.SupersededBy"/>),
/// as System, and the ONE executor (<see cref="PackageUninstallExecutor"/>) retires it — module
/// retired, hubs closed, install record removed when there is one, and the partition torn down
/// through the platform's whole-partition teardown. The executor refuses by name and touches nothing
/// when the old partition holds user data, another installed package requires it, or (for an orphan
/// with no install record) its root is not a package root.</para>
///
/// <para><b>Nothing happens without the declaration.</b> A package merely missing from the
/// registry, or a partition that looks like a leftover, is never retired here; only an id an
/// installed package's own manifest names. An id that is not present on this instance (no install
/// record, no partition root) writes nothing.</para>
///
/// <para><b>Idempotent, the same on every replica.</b> The request id is derived from the superseded
/// id, the superseding id and its version, so replicas collide on ONE node, a re-run of the same
/// version writes nothing new, and a NEW version of the superseding package tries again once (after
/// a refusal — e.g. once the user data was moved).</para>
///
/// <para>Runs at the boot default install (over every install record) and after every install
/// through the funnel (<see cref="PackageInstaller.Install"/>). Never faults.</para>
/// </summary>
public static class PackageSupersession
{
    /// <summary>The request-id prefix of a supersession retire.</summary>
    public const string RequestPrefix = "supersede";

    /// <summary>One superseded package and the installed package that declares it.</summary>
    /// <param name="Superseded">The package id being replaced.</param>
    /// <param name="SupersededBy">The installed package whose manifest declares it.</param>
    /// <param name="Version">The superseding package's version — part of the request identity.</param>
    public sealed record Retirement(string Superseded, string SupersededBy, string? Version);

    /// <summary>What one pass did.</summary>
    /// <param name="Requested">Request paths written now.</param>
    /// <param name="AlreadyRequested">Request paths that existed already (another replica, an earlier pass).</param>
    /// <param name="NotHere">Superseded ids with neither an install record nor a partition root here.</param>
    /// <param name="Refused">Declarations not acted on, with why.</param>
    public sealed record Outcome(
        ImmutableList<string> Requested,
        ImmutableList<string> AlreadyRequested,
        ImmutableList<string> NotHere,
        ImmutableList<string> Refused)
    {
        /// <summary>Nothing done.</summary>
        public static Outcome Empty { get; } = new([], [], [], []);
    }

    /// <summary>
    /// The retirements the declarations of <paramref name="superseders"/> ask for. Pure. An id is
    /// skipped (and named in <c>refused</c>) when it is malformed (blank, padded, contains a path
    /// separator), names the declaring package itself, or names an installed package of a
    /// DIFFERENT source (a package may only supersede its own source's packages).
    /// </summary>
    /// <param name="superseders">The packages whose declarations are read.</param>
    /// <param name="installed">Every install record here.</param>
    public static (ImmutableList<Retirement> Retire, ImmutableList<string> Refused) Decide(
        IReadOnlyList<PackageManifest> superseders, IReadOnlyList<PackageManifest> installed)
    {
        var retire = new List<Retirement>();
        var refused = new List<string>();
        var byId = installed
            .Where(m => !string.IsNullOrWhiteSpace(m.Id))
            .GroupBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var by in superseders.Where(m => !string.IsNullOrWhiteSpace(m.Id)).OrderBy(m => m.Id, StringComparer.Ordinal))
        {
            foreach (var id in (by.Supersedes ?? []).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(id) || id.Trim() != id || id.Any(c => char.IsWhiteSpace(c) || c is '/' or '\\' or ':' or '@'))
                {
                    refused.Add($"{by.Id} declares '{id}' superseded, which is not a package id");
                    continue;
                }
                if (string.Equals(id, by.Id, StringComparison.OrdinalIgnoreCase))
                {
                    refused.Add($"{by.Id} declares itself superseded — ignored");
                    continue;
                }
                if (byId.TryGetValue(id, out var old)
                    && !string.IsNullOrWhiteSpace(old.Source) && !string.IsNullOrWhiteSpace(by.Source)
                    && !string.Equals(old.Source, by.Source, StringComparison.OrdinalIgnoreCase))
                {
                    refused.Add($"{by.Id} (source {by.Source}) declares '{id}' superseded, but '{id}' is installed from the source "
                                + $"{old.Source} — a package supersedes only its own source's packages");
                    continue;
                }
                retire.Add(new Retirement(id, by.Id, by.Version));
            }
        }
        return ([.. retire.DistinctBy(r => (r.Superseded.ToLowerInvariant(), r.SupersededBy.ToLowerInvariant()))], [.. refused]);
    }

    /// <summary>The request id a retirement is written at — the same on every replica, a new one per
    /// version of the superseding package. Pure.</summary>
    /// <param name="retirement">The retirement.</param>
    public static string RequestIdFor(Retirement retirement)
    {
        var identity = $"{retirement.Superseded.Length}:{retirement.Superseded}|{retirement.SupersededBy.Length}:{retirement.SupersededBy}|{retirement.Version ?? "-"}";
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity)))[..16].ToLowerInvariant();
        return ActivationRecycle.Segment($"{RequestPrefix}-{retirement.Superseded}-by-{retirement.SupersededBy}") + "-" + hash;
    }

    /// <summary>
    /// The boot pass: reads every install record and acts on every declaration among them. Never
    /// faults; emits once.
    /// </summary>
    /// <param name="hub">The mesh hub.</param>
    /// <param name="logger">Receives every decision.</param>
    public static IObservable<Outcome> Retire(IMessageHub hub, ILogger logger) =>
        ModuleDependencyFloor.ReadInstalled(hub)
            .SelectMany(installed => Act(hub, installed.Where(m => m.Supersedes is { Count: > 0 }).ToList(), installed, logger))
            .Catch((Exception ex) =>
            {
                logger.LogError(ex, "[Supersede] the superseded packages could not be retired this pass: {Reason}. The next pass decides again.", ex.Message);
                return Observable.Return(Outcome.Empty);
            });

    /// <summary>
    /// After an install of <paramref name="superseder"/> through the funnel: acts on its declaration
    /// alone. Nothing declared ⇒ nothing is read and nothing is written. Never faults; emits once.
    /// </summary>
    /// <param name="hub">The mesh hub.</param>
    /// <param name="superseder">The package just installed or updated.</param>
    /// <param name="logger">Receives every decision.</param>
    public static IObservable<Outcome> RetireFor(IMessageHub hub, PackageManifest superseder, ILogger? logger) =>
        superseder.Supersedes is not { Count: > 0 }
            ? Observable.Return(Outcome.Empty)
            : ModuleDependencyFloor.ReadInstalled(hub)
                .SelectMany(installed => Act(hub, [superseder], installed, logger))
                .Catch((Exception ex) =>
                {
                    logger?.LogError(ex, "[Supersede] {Package}: the packages it supersedes could not be retired after its install: {Reason}. "
                                         + "The next boot decides again.", superseder.Id, ex.Message);
                    return Observable.Return(Outcome.Empty);
                });

    private static IObservable<Outcome> Act(
        IMessageHub hub, IReadOnlyList<PackageManifest> superseders, IReadOnlyList<PackageManifest> installed, ILogger? logger)
    {
        var (retire, refused) = Decide(superseders, installed);
        foreach (var line in refused)
            logger?.LogWarning("[Supersede] {Line}", line);
        if (retire.Count == 0)
            return Observable.Return(Outcome.Empty with { Refused = refused });
        var storage = hub.ServiceProvider.GetService<IStorageAdapter>();
        var access = hub.ServiceProvider.GetRequiredService<AccessService>();
        var recorded = installed.Select(m => m.Id).ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
        return retire.ToObservable()
            .Select(r => Observable.Defer(() => One(hub, storage, access, recorded, r, logger)))
            .Concat()
            .Aggregate(Outcome.Empty with { Refused = refused }, (acc, step) => step.Kind switch
            {
                StepKind.Requested => acc with { Requested = acc.Requested.Add(step.Subject) },
                StepKind.AlreadyRequested => acc with { AlreadyRequested = acc.AlreadyRequested.Add(step.Subject) },
                StepKind.NotHere => acc with { NotHere = acc.NotHere.Add(step.Subject) },
                _ => acc with { Refused = acc.Refused.Add(step.Subject) },
            });
    }

    private enum StepKind { Requested, AlreadyRequested, NotHere, Refused }

    private sealed record Step(StepKind Kind, string Subject);

    private static IObservable<Step> One(
        IMessageHub hub, IStorageAdapter? storage, AccessService access, ImmutableHashSet<string> recorded, Retirement r, ILogger? logger)
    {
        var path = PackageUninstall.PathAt(RequestIdFor(r));
        if (storage is null)
            return Observable.Return(new Step(StepKind.Refused, $"{r.Superseded}: this host has no storage adapter to read it"));
        IObservable<bool> Exists(string p) => access.RunAsSystem(() => storage.Read(p, hub.JsonSerializerOptions).Take(1).DefaultIfEmpty(null))
            .Select(n => n is not null);
        // Present = an install record OR a partition root. Neither ⇒ nothing is written (idempotent).
        var present = recorded.Contains(r.Superseded) ? Observable.Return(true) : Exists(r.Superseded);
        return present.SelectMany(here => !here
                ? Observable.Return(new Step(StepKind.NotHere, r.Superseded))
                : Exists(path).SelectMany(already => already
                    ? Observable.Return(new Step(StepKind.AlreadyRequested, path))
                    : PackageUninstall.RequestAt(hub, new PackageUninstallRequest
                        {
                            Package = r.Superseded,
                            Reason = $"superseded by the package '{r.SupersededBy}'{(r.Version is { Length: > 0 } v ? $" {v}" : "")} — its released manifest declares supersedes: [{r.Superseded}]",
                            SupersededBy = r.SupersededBy,
                        }, RequestIdFor(r))
                        .Select(ticket => ticket.Accepted
                            ? new Step(StepKind.Requested, ticket.Path ?? path)
                            : new Step(StepKind.Refused, $"{r.Superseded}: {ticket.Refusal}"))
                        // A create that collides: another replica wrote the same request first.
                        .Catch((Exception _) => Observable.Return(new Step(StepKind.AlreadyRequested, path)))))
            .Do(step => logger?.LogInformation("[Supersede] {Superseded} (superseded by {By}): {Kind} {Subject}",
                r.Superseded, r.SupersededBy, step.Kind, step.Subject))
            .Catch((Exception ex) => Observable.Return(new Step(StepKind.Refused, $"{r.Superseded}: {ex.Message}")));
    }
}
