using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeshWeaver.GitSync;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Plugin.Packaging;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// Turns an <see cref="InstanceCombo"/> — what an instance actually runs, as
/// <see cref="InstanceComboReader"/> states it — into a materialised repo-root directory that
/// <c>mw-plugin-test</c> can verify: every module's files at its RECORDED ref under
/// <c>&lt;workRoot&gt;/&lt;ModuleId&gt;/</c>, plus a MANIFEST
/// (<see cref="ManifestFileName"/>) naming module → resolved ref → content hash, so the gate's
/// verdict can name its exact input. Step 2 of the Candidate Release Protocol's instance gate
/// (<c>Doc/Architecture/CandidateReleaseProtocol</c> — "What is missing is only the combo
/// assembler").
///
/// <para><b>Refs resolve by fidelity, and moving refs are REFUSED by default.</b> A gate run on a
/// moving ref is not evidence — two runs can resolve to different content — and must never
/// silently become one:</para>
/// <list type="bullet">
///   <item>an exact commit sha (a GitSync entry's <c>lastSyncCommitSha</c>, an install record's
///     sha-shaped ref) fetches directly — <see cref="MaterializationPin.ExactCommit"/>;</item>
///   <item>a recorded <see cref="PackageCoordinate.ModuleVersion"/> with only a movable fetch ref
///     fetches and then PROVES itself against the tree's <c>manifest.lock</c> —
///     <see cref="MaterializationPin.VerifiedModuleVersion"/> on match, a NAMED failure
///     otherwise (degraded to <see cref="MaterializationPin.Moving"/> only under the explicit
///     <see cref="ComboAssemblyOptions.AllowMoving"/> flag);</item>
///   <item>a branch/tag with no proof needs <see cref="ComboAssemblyOptions.AllowMoving"/>, and
///     the manifest stamps the pin as moving;</item>
///   <item>a module with nothing recorded cannot be materialised at all — the error names it.</item>
/// </list>
///
/// <para><b>The install record's commit is the reference</b> (MeshWeaver#3848, decision "Record
/// commit on install"): the registry's install response names the commit it served and the record
/// stores it as <see cref="PackageCoordinate.InstalledFromRef"/>, so a package is fetched at THAT
/// commit and its tree must prove the recorded module version there — never at the source's moving
/// <c>HEAD</c>. A record written before the decision carries no commit and keeps the old path until
/// its next update restamps it; nothing backfills it.</para>
///
/// <para><b>Retired, not verifiable.</b> A module whose source folder is absent at its fetch ref AND
/// at the source's <c>HEAD</c> is <see cref="ModuleAssemblyStatus.Retired"/>: reported, and not
/// failing the run (<see cref="ComboAssemblyReport.Success"/>).</para>
///
/// <para><b>Breadth-complete.</b> Every module is attempted (or refused) independently; a fetch
/// failure is a NAMED failure for exactly the modules riding that fetch, and the run continues to
/// collect ALL failures rather than stopping at the first — the same reporting doctrine as the
/// protocol's closure walk.</para>
///
/// <para><b>Fetching reuses the existing machinery.</b> The fetch seam is
/// <see cref="IGitHubRepoClient.Fetch(string,string,string?,string)"/>'s delegate shape (the same
/// one <see cref="NodeRepoPackageSource"/> is built on); package-coordinate modules go through
/// <see cref="NodeRepoPackageSource.FetchPackageFiles"/> against a snapshot fetched ONCE per
/// (repo, ref) — no per-module refetch, no hand-rolled git. GitSync-coordinate modules fetch the
/// recorded <c>subdirectory</c> at the recorded sha — a single shallow pack, never a full-history
/// clone.</para>
///
/// <para>Reactive end to end; the blocking file writes ride the injected <see cref="IIoPool"/>.
/// Cold: nothing fetches or writes until Subscribe. The one Task bridge lives in the
/// <c>mw-combo-assemble</c> console tool's <c>Program.cs</c>.</para>
/// </summary>
public sealed class InstanceComboAssembler
{
    /// <summary>The manifest file written at the work root. A plain file — never a top-level
    /// folder — so <c>mw-plugin-test</c>'s package discovery cannot mistake it for a module.</summary>
    public const string ManifestFileName = "combo-assembly.json";

    /// <summary>Serializer for the combo INPUT and the manifest OUTPUT: web casing, indented,
    /// enums as strings — the manifest is read by humans and by the gate reporter alike.</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Func<string, string, string?, string, IObservable<RepoSnapshot>> fetch;
    private readonly Func<string, string, string?, string, Func<string, bool>, IObservable<RepoSnapshot>>? fetchFiltered;
    private readonly IIoPool filePool;
    private readonly ComboAssemblyOptions options;
    private readonly ILogger? logger;

    /// <summary>
    /// Creates an assembler over a fetch seam and a file pool.
    /// </summary>
    /// <param name="fetch">Snapshot fetch: (repositoryUrl, gitRef, subdirectory, accessToken) →
    /// one <see cref="RepoSnapshot"/>. Production wires
    /// <see cref="IGitHubRepoClient.Fetch(string,string,string?,string)"/>; tests hand in an
    /// in-memory fake — no network.</param>
    /// <param name="filePool">The pool the blocking file writes run on (never a hub scheduler).</param>
    /// <param name="options">Policy + bounds; defaults refuse moving refs and incomplete combos.</param>
    /// <param name="logger">Diagnostics.</param>
    /// <param name="fetchFiltered">Optional single-file fetch (the client's filtered
    /// <c>Fetch</c>): how a git-synced module — fetched as a SUBDIRECTORY, whose snapshot never
    /// carries the repository root — still reads its repository's <c>plugin-gate.allow</c>.
    /// Absent, such a module honours no known debt (the stricter reading).</param>
    public InstanceComboAssembler(
        Func<string, string, string?, string, IObservable<RepoSnapshot>> fetch,
        IIoPool filePool,
        ComboAssemblyOptions? options = null,
        ILogger? logger = null,
        Func<string, string, string?, string, Func<string, bool>, IObservable<RepoSnapshot>>? fetchFiltered = null)
    {
        this.fetch = fetch;
        this.fetchFiltered = fetchFiltered;
        this.filePool = filePool;
        this.options = options ?? new ComboAssemblyOptions();
        this.logger = logger;
    }

    /// <summary>
    /// Assembles <paramref name="combo"/> into <paramref name="workRoot"/>. Cold — subscribe to
    /// run it. Emits the full report once (the same content as the manifest file), then completes;
    /// it never faults on a per-module problem — failures are entries, so the caller always learns
    /// everything that went wrong, not just the first thing.
    /// </summary>
    /// <param name="combo">The instance's combo, as the reader stated it.</param>
    /// <param name="workRoot">The directory to materialise into (created if missing). Its
    /// top-level folders become the repo root <c>mw-plugin-test</c> takes.</param>
    public IObservable<ComboAssemblyReport> Assemble(InstanceCombo combo, string workRoot) =>
        Observable.Defer(() =>
        {
            var report = new ComboAssemblyReport
            {
                AssembledAt = DateTimeOffset.UtcNow,
                ComboReadAt = combo.ReadAt,
                ComboIsComplete = combo.IsComplete,
                AllowMoving = options.AllowMoving,
                AllowIncomplete = options.AllowIncomplete,
                ComboCaveats = combo.Caveats,
            };

            if (!combo.IsComplete && !options.AllowIncomplete)
                return Finish(workRoot, report with
                {
                    FatalError =
                        "the combo is INCOMPLETE — a source query failed when it was read, so its "
                        + "module list is known to be short. A gate over a partial set would read "
                        + "as though it verified the instance; pass --allow-incomplete to assemble "
                        + "what WAS read anyway.",
                });

            if (combo.Modules.Count == 0)
                return Finish(workRoot, report with
                {
                    FatalError =
                        "the combo carries no modules — there is nothing to assemble, and a gate "
                        + "over an empty root would pass vacuously.",
                });

            var plans = combo.Modules.Select(Plan).ToImmutableList();
            var refused = plans
                .Where(plan => plan.Fetch is null)
                .Select(plan => Entry(plan.Module) with
                {
                    Status = plan.ErrorStatus,
                    Error = plan.Error,
                })
                .ToImmutableList();

            // ONE fetch per (repo, ref, subdirectory) — package modules of the same node repo at
            // the same ref share a single snapshot instead of refetching per module.
            var groups = plans
                .Where(plan => plan.Fetch is not null)
                .GroupBy(plan => (
                    plan.Fetch!.RepositoryUrl,
                    plan.Fetch.GitRef,
                    Subdirectory: plan.Fetch.Subdirectory ?? ""))
                .OrderBy(group => group.Key)
                .ToImmutableList();

            return groups
                .Select(group => MaterializeGroup(
                    group.Key.RepositoryUrl,
                    group.Key.GitRef,
                    group.Key.Subdirectory.Length == 0 ? null : group.Key.Subdirectory,
                    group.ToImmutableList(),
                    workRoot))
                .ToObservable().Concat().ToList()
                .Select(materialized => report with
                {
                    Modules = refused
                        .Concat(materialized.SelectMany(entries => entries))
                        .OrderBy(entry => entry.ModuleId, StringComparer.OrdinalIgnoreCase)
                        .ToImmutableList(),
                })
                .SelectMany(complete => Finish(workRoot, complete));
        });

    // ══════════════════════════════════════════════════════════════════════════
    //  Planning — pure, per module; refusals happen HERE, before any fetch
    // ══════════════════════════════════════════════════════════════════════════

    /// <summary>What one module needs fetched: which repo at which ref, GitSync's subdirectory
    /// (fetch-relative) OR the package folder to filter (whole-repo fetch), the pin the
    /// materialisation claims, and whether it must prove itself against the recorded
    /// module version.</summary>
    private sealed record FetchSpec(
        string RepositoryUrl,
        string GitRef,
        string? Subdirectory,
        string? FolderFilter,
        MaterializationPin Pin,
        bool RequireModuleVersionMatch);

    private sealed record ModulePlan(ModuleCoordinate Module)
    {
        public FetchSpec? Fetch { get; init; }

        /// <summary>What the roll lands when the head this plan fetches declares a platform floor the
        /// candidate does NOT meet: the release the hold names for a registry package, the installed
        /// content for a git sync. Null for a plan that is not a guess at the head.</summary>
        public ModulePlan? WhenHeadIsAbove { get; init; }

        public string ErrorStatus { get; init; } = ModuleAssemblyStatus.Failed;
        public string? Error { get; init; }

        public static ModulePlan Refuse(ModuleCoordinate module, string error) =>
            new(module) { ErrorStatus = ModuleAssemblyStatus.Refused, Error = error };

        public static ModulePlan Fail(ModuleCoordinate module, string error) =>
            new(module) { ErrorStatus = ModuleAssemblyStatus.Failed, Error = error };
    }

    private ModulePlan Plan(ModuleCoordinate module)
    {
        if (InvalidModuleIdReason(module.ModuleId) is { } idReason)
            return ModulePlan.Refuse(module,
                $"module id '{module.ModuleId}' cannot name a directory ({idReason}).");

        var syncRepo = NullIfBlank(module.GitSync?.RepositoryUrl);
        var syncSha = NullIfBlank(module.GitSync?.LastSyncCommitSha);
        var subdirectory = NullIfBlank(module.GitSync?.Subdirectory);
        // 🚨 A sync DECLINED for a platform floor the CANDIDATE meets lands on the roll — and it
        // lands the source's branch HEAD of that day, not the commit the declined attempt read
        // (that record is only rewritten by an attempt: memex-cloud's said Nov 18 for a week, a
        // commit that predates the type its sibling already uses). So verify the head the roll
        // would land, resolved to an exact sha at assembly (ResolvedCommit) and stamped MOVING.
        if (syncRepo is not null
            && module.GitSync is { DeclinedCommitSha.Length: > 0, DeclinedFloor: { } floor }
            && ComboAssemblyOptions.ParsePlatform(floor) is { } floorVersion
            && ComboAssemblyOptions.ParsePlatform(options.CandidatePlatform) is { } candidate
            && candidate >= floorVersion)
        {
            var branch = NullIfBlank(module.GitSync.Branch) ?? "HEAD";
            options.Output.WriteLine(
                $"  {module.ModuleId}: sync declined for platform >= {floor}; candidate "
                + $"{options.CandidatePlatform} meets it, so the roll lands '{branch}' HEAD — "
                + $"verified instead of the installed {syncSha?[..Math.Min(12, syncSha.Length)] ?? "(none)"}.");
            return new ModulePlan(module)
            {
                Fetch = new FetchSpec(syncRepo, branch, subdirectory, FolderFilter: null,
                    MaterializationPin.Moving, RequireModuleVersionMatch: false),
                WhenHeadIsAbove = PlanInstalled(module),
            };
        }

        // 🚨 The same rule for a package installed from the REGISTRY, whose hold is recorded on the
        // install record instead of a sync entry. Only the sync half was read, so the gate composed
        // dependents at their newest beside AI, Mail and Process at their OLD installed versions and
        // reported their unmet `requires` as Reds of the candidate (measured 2026-12-22: nine of
        // thirteen). A module a sync owns is decided above: its sync, not the registry, lands it.
        if (syncRepo is null
            && module.Package is { } held
            && PackagePlatformFloorGate.HeldFloorOf(held.HeldUpdate) is { } heldFloor
            && ResolveSourceRepository(held.SourceName) is { } heldRepo
            && PlatformFloor.Evaluate(heldFloor, options.CandidatePlatform).Kind
                == PlatformFloorKind.Satisfied)
        {
            var heldFolder = NullIfBlank(held.PackageId) ?? module.ModuleId;
            options.Output.WriteLine(
                $"  {module.ModuleId}: update held for platform >= {heldFloor}; candidate "
                + $"{options.CandidatePlatform} meets it, so the roll lands the source's newest — "
                + $"verified at '{HeadRef}' instead of the installed "
                + $"{NullIfBlank(held.Version) ?? "(unversioned)"}.");
            return new ModulePlan(module)
            {
                Fetch = new FetchSpec(heldRepo, HeadRef, Subdirectory: null, heldFolder,
                    MaterializationPin.Moving, RequireModuleVersionMatch: false),
                // The registry serves the last PUBLISHED version, which the head can be ahead of:
                // main's AI already asked for a newer platform while the registry still served the
                // version the hold names. That release is what the roll lands then, not the installed
                // one. A release tag that cannot be read fails the module by name, never a guess.
                WhenHeadIsAbove = PackagePlatformFloorGate.HeldVersionOf(held.HeldUpdate) is { } heldVersion
                    ? new ModulePlan(module)
                    {
                        Fetch = new FetchSpec(heldRepo, $"{heldFolder}/v{heldVersion}", Subdirectory: null,
                            heldFolder, MaterializationPin.Moving, RequireModuleVersionMatch: false),
                    }
                    : PlanInstalled(module),
            };
        }
        return PlanInstalled(module);
    }

    /// <summary>The plan for the content the instance has INSTALLED now, whatever update waits.</summary>
    private ModulePlan PlanInstalled(ModuleCoordinate module)
    {
        var syncRepo = NullIfBlank(module.GitSync?.RepositoryUrl);
        var syncSha = NullIfBlank(module.GitSync?.LastSyncCommitSha);
        var subdirectory = NullIfBlank(module.GitSync?.Subdirectory);
        var package = module.Package;
        var recordedModuleVersion = NullIfBlank(package?.ModuleVersion);

        // 1. The sync entry with an exact sha — the production majority, and the one coordinate
        //    that names repo, ref AND folder all at once.
        if (syncRepo is not null && syncSha is not null && LooksLikeCommitSha(syncSha))
            return new ModulePlan(module)
            {
                Fetch = new FetchSpec(syncRepo, syncSha, subdirectory, FolderFilter: null,
                    MaterializationPin.ExactCommit, RequireModuleVersionMatch: false),
            };

        // 2. The install record, when its source resolves to a repo.
        if (package is not null)
        {
            var packageRepo = ResolveSourceRepository(package.SourceName);
            if (packageRepo is not null)
            {
                var folder = NullIfBlank(package.PackageId) ?? module.ModuleId;
                var installedRef = NullIfBlank(package.InstalledFromRef);
                var version = NullIfBlank(package.Version);

                // The commit the install recorded (MeshWeaver#3848 — the registry's install
                // response names the commit it served, and the record stores it). Fetched
                // directly, and when the record also claims a module version the tree at that
                // commit must PROVE it: content that diverges from its recorded commit fails.
                if (installedRef is not null && LooksLikeCommitSha(installedRef))
                    return PackagePlan(packageRepo, installedRef, MaterializationPin.ExactCommit,
                        requireMatch: recordedModuleVersion is not null);
                if (version is not null && LooksLikeCommitSha(version))
                    return PackagePlan(packageRepo, version, MaterializationPin.ExactCommit,
                        requireMatch: false);
                if (recordedModuleVersion is not null)
                    // No exact GIT ref, but the record claims an exact IDENTITY (a content hash
                    // over the module's own files). Fetch the best movable ref — the node repos'
                    // per-module release tag ({Module}/vX.Y.Z) when a version is recorded, else
                    // the recorded ref, else HEAD — and PROVE the tree against the recorded hash.
                    // An exact commit in installedRef never reaches here: the branches above
                    // return it first, so installedRef is movable (HEAD, a branch) on this path.
                    // 🚨 The release tag wins over a recorded MOVABLE ref (MeshWeaver#4413): a record
                    // written before the commit was recorded carries installedFromRef "HEAD" — a
                    // ref that has moved on since — and `installedRef ?? tag` let that "HEAD"
                    // shadow the release tag that names the installed bytes, so every package
                    // that had not updated since (Chess, QualityTime, RolePlay on control: the
                    // tag's manifest.lock carries EXACTLY the recorded moduleVersion) failed the
                    // proof against a newer HEAD and dragged the whole combo to NotVerifiable.
                    return PackagePlan(packageRepo,
                        version is not null
                            ? $"{folder}/v{version}"
                            : installedRef ?? "HEAD",
                        MaterializationPin.VerifiedModuleVersion, requireMatch: true);
                if (options.AllowMoving)
                    return PackagePlan(packageRepo, installedRef ?? version ?? "HEAD",
                        MaterializationPin.Moving, requireMatch: false);
                return ModulePlan.Refuse(module, MovingRefusal(module));

                ModulePlan PackagePlan(string repo, string gitRef, MaterializationPin pin,
                    bool requireMatch) =>
                    new(module)
                    {
                        Fetch = new FetchSpec(repo, gitRef, Subdirectory: null, folder, pin,
                            requireMatch),
                    };
            }

            if (syncRepo is null)
                return ModulePlan.Fail(module,
                    $"no repository is known for source '{package.SourceName ?? "(unnamed)"}' — "
                    + "an install record names its source but not its repo; pass "
                    + "--source <name>=<url> (or --default-source <url>).");
        }

        // 3. The sync entry without an exact sha — a branch, or a recorded value that is not a
        //    sha. Movable, so it needs proof or the explicit flag.
        if (syncRepo is not null)
        {
            var movingRef = syncSha ?? NullIfBlank(module.GitSync?.Branch) ?? "HEAD";
            if (recordedModuleVersion is not null)
                return new ModulePlan(module)
                {
                    Fetch = new FetchSpec(syncRepo, movingRef, subdirectory, FolderFilter: null,
                        MaterializationPin.VerifiedModuleVersion, RequireModuleVersionMatch: true),
                };
            if (options.AllowMoving)
                return new ModulePlan(module)
                {
                    Fetch = new FetchSpec(syncRepo, movingRef, subdirectory, FolderFilter: null,
                        MaterializationPin.Moving, RequireModuleVersionMatch: false),
                };
            return ModulePlan.Refuse(module, MovingRefusal(module));
        }

        // 4. Nothing names a repository in either shape — no flag can help.
        return ModulePlan.Refuse(module,
            $"module '{module.ModuleId}' names no repository in either shape (no sync entry "
            + "repositoryUrl, no resolvable install-record source) — it cannot be materialised "
            + "from what is recorded.");
    }

    private static string MovingRefusal(ModuleCoordinate module) =>
        $"module '{module.ModuleId}' is pinned only to "
        + (module.Fidelity == RefFidelity.Unrecorded
            ? "nothing — no ref is recorded at all"
            : $"a MOVING ref ('{module.ProvenanceRef}')")
        + ". Two runs of this combo can resolve it to different content, so a gate run on it is "
        + "not evidence. Pass --allow-moving to materialise it anyway (the manifest will stamp "
        + "the pin as moving).";

    private string? ResolveSourceRepository(string? sourceName) =>
        sourceName is not null && options.SourceRepositories.TryGetValue(sourceName, out var repo)
            ? repo
            : NullIfBlank(options.DefaultSourceRepository);

    // ══════════════════════════════════════════════════════════════════════════
    //  Fetch + materialise
    // ══════════════════════════════════════════════════════════════════════════

    private IObservable<ImmutableList<ModuleAssembly>> MaterializeGroup(
        string repositoryUrl, string gitRef, string? subdirectory,
        ImmutableList<ModulePlan> members, string workRoot)
    {
        options.Output.WriteLine(
            $"fetching {repositoryUrl} @ {gitRef}"
            + (subdirectory is null ? "" : $" (subdirectory {subdirectory})")
            + $" for {members.Count} module(s)…");
        return fetch(repositoryUrl, gitRef, subdirectory, options.AccessToken)
            .Take(1)
            .Timeout(options.FetchTimeout)
            .SelectMany(snapshot => members
                .Select(member => MaterializeModule(member, snapshot, workRoot))
                .ToObservable().Concat().ToList()
                .SelectMany(outcomes => ConfirmRetirement(
                        repositoryUrl, gitRef, subdirectory,
                        outcomes.Where(o => o.LandsInstead is null).ToImmutableList())
                    .SelectMany(entries => MaterializeWhenHeadIsAbove(
                            [.. outcomes.Select(o => o.LandsInstead).OfType<ModulePlan>()],
                            workRoot)
                        .Select(kept => entries.AddRange(kept)))))
            .Catch((Exception exception) =>
            {
                var error =
                    $"fetch of '{repositoryUrl}' at '{gitRef}' failed within the "
                    + $"{options.FetchTimeout.TotalSeconds:F0}s budget: "
                    + $"{exception.GetType().Name}: {exception.Message}";
                logger?.LogWarning(exception,
                    "[ComboAssembly] fetch of {Repo} at {Ref} failed — {Count} module(s) named "
                    + "as failed; the run continues.", repositoryUrl, gitRef, members.Count);
                options.Output.WriteLine($"  RED {error}");
                return Observable.Return(members
                    .Select(member => Entry(member.Module) with
                    {
                        Status = ModuleAssemblyStatus.Failed,
                        RepositoryUrl = repositoryUrl,
                        RequestedRef = gitRef,
                        Error = error,
                    })
                    .ToImmutableList());
            });
    }

    /// <summary>
    /// Materialises what the roll lands for the modules whose head the candidate cannot take.
    /// Terminates: such a plan carries no <see cref="ModulePlan.WhenHeadIsAbove"/> of its own.
    /// </summary>
    private IObservable<ImmutableList<ModuleAssembly>> MaterializeWhenHeadIsAbove(
        ImmutableList<ModulePlan> plans, string workRoot)
    {
        var refused = plans.Where(plan => plan.Fetch is null)
            .Select(plan => Entry(plan.Module) with { Status = plan.ErrorStatus, Error = plan.Error })
            .ToImmutableList();
        return plans
            .SelectMany(plan => plan.Fetch is { } spec ? new[] { (Plan: plan, Spec: spec) } : [])
            .GroupBy(item => (item.Spec.RepositoryUrl, item.Spec.GitRef, item.Spec.Subdirectory))
            .Select(group => MaterializeGroup(group.Key.RepositoryUrl, group.Key.GitRef,
                group.Key.Subdirectory, [.. group.Select(item => item.Plan)], workRoot))
            .ToObservable().Concat().ToList()
            .Select(groups => refused.AddRange(groups.SelectMany(entries => entries)));
    }

    /// <summary>The platform floor the fetched root declares, or null when it declares none or its
    /// root cannot be read as JSON (the gate then reports the broken root itself).</summary>
    private static string? DeclaredFloor(IReadOnlyList<RepoFile> files)
    {
        var root = files.FirstOrDefault(file =>
            string.Equals(file.Path, "index.json", StringComparison.OrdinalIgnoreCase));
        if (root is null)
            return null;
        try
        {
            using var document = JsonDocument.Parse(root.Content);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty("content", out var content)
                   && content.ValueKind == JsonValueKind.Object
                   && content.TryGetProperty("minMeshVersion", out var floor)
                   && floor.ValueKind == JsonValueKind.String
                ? NullIfBlank(floor.GetString())
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>One module's materialisation outcome, plus whether its folder was ABSENT from the
    /// fetched tree — the one failure <see cref="ConfirmRetirement"/> re-examines.</summary>
    private sealed record ModuleOutcome(ModulePlan Plan, ModuleAssembly Entry, bool Absent)
    {
        /// <summary>The plan for what the roll lands when the fetched head is not it: nothing was
        /// written, and this is materialised instead. Null when the fetched tree is what lands.</summary>
        public ModulePlan? LandsInstead { get; init; }
    }

    private IObservable<ModuleOutcome> MaterializeModule(
        ModulePlan plan, RepoSnapshot snapshot, string workRoot)
    {
        var spec = plan.Fetch!;
        var baseline = Entry(plan.Module) with
        {
            RepositoryUrl = spec.RepositoryUrl,
            RequestedRef = spec.GitRef,
            ResolvedCommit = snapshot.CommitSha,
        };
        return SelectModuleFiles(spec, snapshot)
            .SelectMany(files =>
            {
                // 🚨 An empty selection is ABSENCE only when the snapshot's listing is complete
                // (MeshWeaver#6742). A truncated tree omits files it never names, so a folder
                // missing from it is INDETERMINATE: the module stays failed and is never handed
                // to ConfirmRetirement, which would otherwise retire a package that may still
                // exist and let the verdict go Green on a partial listing.
                if (files.Count == 0)
                    return Observable.Return(snapshot.ListingIsComplete
                        ? new ModuleOutcome(plan, baseline with
                        {
                            Status = ModuleAssemblyStatus.Failed,
                            Error = AbsentError(spec, spec.GitRef),
                        }, Absent: true)
                        : new ModuleOutcome(plan, baseline with
                        {
                            Status = ModuleAssemblyStatus.Failed,
                            Error = IndeterminateListingError(spec, spec.GitRef, snapshot.CommitSha),
                        }, Absent: false));

                // 🚨 A NON-empty selection from a truncated listing is just as indeterminate
                // (MeshWeaver#7316): the tree names SOME of the module's files and omits others it
                // never listed, so the file set is incomplete in a way nothing downstream can see.
                // Not even a matching moduleVersion proves it — that is read from the manifest.lock
                // the listing happened to name, not from the files it left out. Never Materialized.
                if (!snapshot.ListingIsComplete)
                    return Observable.Return(new ModuleOutcome(plan, baseline with
                    {
                        Status = ModuleAssemblyStatus.Failed,
                        Error = PartialListingError(spec, spec.GitRef, snapshot.CommitSha, files.Count),
                    }, Absent: false));

                if (files.Select(f => InvalidPathReason(f.Path)).FirstOrDefault(r => r is not null)
                    is { } pathReason)
                    return Observable.Return(new ModuleOutcome(plan, baseline with
                    {
                        Status = ModuleAssemblyStatus.Failed,
                        Error = $"the fetched tree carries an unsafe path ({pathReason}) — "
                                + "refusing to write it.",
                    }, Absent: false));

                // The head may have moved past the floor the hold recorded. A floor the candidate
                // does not meet is not what the roll lands.
                if (plan.WhenHeadIsAbove is { } instead
                    && PlatformFloor.Evaluate(DeclaredFloor(files), options.CandidatePlatform)
                        is { Kind: PlatformFloorKind.Held } unmet)
                {
                    options.Output.WriteLine(
                        $"  {plan.Module.ModuleId}: the head needs platform >= {unmet.Floor}, above candidate "
                        + $"{options.CandidatePlatform}, so the roll does not land it — verified at "
                        + $"'{instead.Fetch?.GitRef ?? "(no readable ref)"}' instead.");
                    return Observable.Return(
                        new ModuleOutcome(plan, baseline, Absent: false) { LandsInstead = instead });
                }

                var verdict = VerifyModuleVersion(plan, spec, files, baseline);
                if (verdict.Failed is not null)
                    return Observable.Return(new ModuleOutcome(plan, verdict.Failed, Absent: false));

                return WithKnownDebt(verdict.Entry, spec, snapshot, plan.Module.ModuleId)
                    .SelectMany(withDebt => filePool.InvokeBlocking(ct =>
                            WriteModule(workRoot, plan.Module.ModuleId, files, ct))
                    .Select(written => new ModuleOutcome(plan, withDebt with
                    {
                        Status = ModuleAssemblyStatus.Materialized,
                        FileCount = files.Count,
                        ContentHash = written.ContentHash,
                        DeclaresRoot = written.DeclaresRoot,
                    }, Absent: false))
                    .Do(outcome => options.Output.WriteLine(
                        $"  ok  {outcome.Entry.ModuleId}: {outcome.Entry.FileCount} file(s) @ "
                        + $"{snapshot.CommitSha} → {outcome.Entry.Pin}")));
            })
            .Catch((Exception exception) =>
            {
                logger?.LogWarning(exception,
                    "[ComboAssembly] materialising {Module} failed.", plan.Module.ModuleId);
                return Observable.Return(new ModuleOutcome(plan, baseline with
                {
                    Status = ModuleAssemblyStatus.Failed,
                    Error = $"{exception.GetType().Name}: {exception.Message}",
                }, Absent: false));
            });
    }

    /// <summary>
    /// The entry with the known debt its source repository declares for it (MeshWeaver#4413) —
    /// read only from a WHOLE-REPOSITORY fetch (a package folder), the one shape whose tree carries
    /// the repository root the file lives at. A malformed file is recorded as such and honours
    /// nothing: a guessed subset could excuse a failure the repository never listed.
    /// </summary>
    private IObservable<ModuleAssembly> WithKnownDebt(
        ModuleAssembly entry, FetchSpec spec, RepoSnapshot snapshot, string moduleId)
    {
        // A package folder arrives as a WHOLE-repository snapshot: the file is in it.
        if (spec.FolderFilter is not null && spec.Subdirectory is null)
            return Observable.Return(DebtFrom(entry, spec, snapshot, snapshot, spec.FolderFilter, moduleId));

        // 🚨 A git-synced module (a SUBDIRECTORY fetch) never carries the repository root, so its
        // source repository's declared debt was invisible and a structurally-unsatisfiable install
        // the repository itself allows (Education's AgenticEngineering, MeshWeaver#4413) read Red on
        // every candidate. Read the one root file at the SAME commit the module was fetched at.
        if (spec.Subdirectory is { } subdirectory && fetchFiltered is not null)
            return fetchFiltered(spec.RepositoryUrl, snapshot.CommitSha, null, options.AccessToken,
                    path => string.Equals(path, ComboKnownDebt.FileName, StringComparison.Ordinal))
                .Take(1)
                .Timeout(options.FetchTimeout)
                .Select(root => DebtFrom(entry, spec, root, snapshot, subdirectory, moduleId))
                // The debt file is an allowance, never evidence: failing to read it means no
                // allowance (every failure counts), never a failed module of its own.
                .Catch((Exception exception) =>
                {
                    logger?.LogWarning(exception,
                        "[ComboAssembly] reading {File} for {Module} failed.", ComboKnownDebt.FileName, moduleId);
                    return Observable.Return(entry with
                    {
                        KnownDebtError = $"{ComboKnownDebt.FileName} in '{spec.RepositoryUrl}' at "
                                         + $"{snapshot.CommitSha} could not be read, so no known debt is "
                                         + $"honoured for '{moduleId}': {exception.GetType().Name}: {exception.Message}",
                    });
                });
        return Observable.Return(entry);
    }

    private ModuleAssembly DebtFrom(
        ModuleAssembly entry, FetchSpec spec, RepoSnapshot source, RepoSnapshot moduleSnapshot,
        string folder, string moduleId)
    {
        try
        {
            var debt = ComboKnownDebt.ForModule(source, folder, moduleId);
            if (debt.Count > 0)
                options.Output.WriteLine(
                    $"  debt {moduleId}: {debt.Count} known-debt entr(ies) declared in "
                    + $"{ComboKnownDebt.FileName} @ {moduleSnapshot.CommitSha}");
            return entry with { KnownDebt = [.. debt.Select(d => d.ToString())] };
        }
        catch (FormatException exception)
        {
            return entry with
            {
                KnownDebtError = $"{ComboKnownDebt.FileName} in '{spec.RepositoryUrl}' at "
                                 + $"{moduleSnapshot.CommitSha} is malformed, so no known debt is "
                                 + $"honoured for '{moduleId}': {exception.Message}",
            };
        }
    }

    private static string AbsentError(FetchSpec spec, string gitRef) =>
        spec.FolderFilter is null
            ? $"the fetch of '{spec.RepositoryUrl}' at '{gitRef}'"
              + (spec.Subdirectory is null ? "" : $" (subdirectory '{spec.Subdirectory}')")
              + " returned no files."
            : $"folder '{spec.FolderFilter}/' does not exist in "
              + $"'{spec.RepositoryUrl}' at '{gitRef}'.";

    /// <summary>Why an empty selection from a TRUNCATED listing proves nothing
    /// (<see cref="RepoSnapshot.ListingIsComplete"/> false, MeshWeaver#6742).</summary>
    private static string IndeterminateListingError(FetchSpec spec, string gitRef, string? commit) =>
        "indeterminate listing: the tree of "
        + $"'{spec.RepositoryUrl}' at '{gitRef}'" + (commit is null ? "" : $" ({commit})")
        + " was TRUNCATED, and "
        + (spec.FolderFilter is null
            ? (spec.Subdirectory is null ? "the fetch" : $"subdirectory '{spec.Subdirectory}'")
            : $"folder '{spec.FolderFilter}/'")
        + " is not in the part that was listed. A partial listing cannot show that it is absent, "
        + "so it is neither materialised nor retired.";

    /// <summary>Why a NON-empty selection from a TRUNCATED listing is not a materialisation
    /// (<see cref="RepoSnapshot.ListingIsComplete"/> false, MeshWeaver#7316).</summary>
    private static string PartialListingError(FetchSpec spec, string gitRef, string? commit, int listed) =>
        "indeterminate listing: the tree of "
        + $"'{spec.RepositoryUrl}' at '{gitRef}'" + (commit is null ? "" : $" ({commit})")
        + $" was TRUNCATED; it names {listed} file(s) of "
        + (spec.FolderFilter is null
            ? (spec.Subdirectory is null ? "the fetch" : $"subdirectory '{spec.Subdirectory}'")
            : $"folder '{spec.FolderFilter}/'")
        + " but a partial listing cannot show the set is complete, so the module is not materialised.";

    /// <summary>The source repository's default branch, as every git transport resolves it.</summary>
    private const string HeadRef = "HEAD";

    /// <summary>
    /// 🚨 <b>Retired, not verifiable</b> (MeshWeaver#3848, policy
    /// <c>record-served-commit-on-install</c>): a module
    /// whose source folder is ABSENT at the ref it was fetched at is RETIRED only when the folder
    /// is absent at the source repository's <c>HEAD</c> as well — the package has left its
    /// source, its content can never be re-materialised, and the verifier reports it without
    /// failing the run. A folder absent at a recorded ref but present at <c>HEAD</c> stays
    /// <see cref="ModuleAssemblyStatus.Failed"/>: the record is wrong, the package is not gone.
    /// A <c>HEAD</c> read that fails proves nothing either way, so the module stays failed and the
    /// line says why. ONE <c>HEAD</c> read per group, and only when a member was absent.
    /// 🚨 Absence counts only from a COMPLETE listing (<see cref="RepoSnapshot.ListingIsComplete"/>,
    /// MeshWeaver#6742): an outcome is marked absent only when the snapshot at its own ref was
    /// complete, and the <c>HEAD</c> snapshot must be complete too — a folder missing from a
    /// truncated tree is indeterminate, and the module stays failed saying so.
    /// </summary>
    private IObservable<ImmutableList<ModuleAssembly>> ConfirmRetirement(
        string repositoryUrl, string gitRef, string? subdirectory,
        ImmutableList<ModuleOutcome> outcomes)
    {
        if (!outcomes.Any(o => o.Absent))
            return Observable.Return(outcomes.Select(o => o.Entry).ToImmutableList());

        IObservable<ImmutableList<ModuleAssembly>> Decide(RepoSnapshot head) =>
            outcomes
                .Select(outcome => !outcome.Absent
                    ? Observable.Return(outcome.Entry)
                    : SelectModuleFiles(outcome.Plan.Fetch! with { GitRef = HeadRef }, head)
                        .Select(files => files.Count == 0
                            ? head.ListingIsComplete
                                ? Retire(outcome, head.CommitSha)
                                : outcome.Entry with
                                {
                                    Error = outcome.Entry.Error + " Whether it was retired could "
                                            + "not be checked: "
                                            + IndeterminateListingError(outcome.Plan.Fetch!,
                                                HeadRef, head.CommitSha),
                                }
                            : outcome.Entry with
                            {
                                Error = outcome.Entry.Error + $" It still exists at '{HeadRef}' "
                                        + $"({head.CommitSha}), so the package is not retired — "
                                        + "the recorded ref does not hold it.",
                            }))
                .ToObservable().Concat().ToList()
                .Select(entries => entries.ToImmutableList());

        // Already read at HEAD: the absence IS the retirement fact, no second read.
        if (string.Equals(gitRef, HeadRef, StringComparison.Ordinal))
            return Observable.Return(outcomes
                .Select(outcome => outcome.Absent
                    ? Retire(outcome, outcome.Entry.ResolvedCommit)
                    : outcome.Entry)
                .ToImmutableList());

        return fetch(repositoryUrl, HeadRef, subdirectory, options.AccessToken)
            .Take(1)
            .Timeout(options.FetchTimeout)
            .SelectMany(Decide)
            .Catch((Exception exception) =>
            {
                logger?.LogWarning(exception,
                    "[ComboAssembly] reading {Repo} at HEAD to confirm a retirement failed — the "
                    + "absent module(s) stay failed.", repositoryUrl);
                return Observable.Return(outcomes
                    .Select(outcome => outcome.Absent
                        ? outcome.Entry with
                        {
                            Error = outcome.Entry.Error + $" Whether it was retired could not be "
                                    + $"checked: reading '{HeadRef}' failed ("
                                    + $"{exception.GetType().Name}: {exception.Message}).",
                        }
                        : outcome.Entry)
                    .ToImmutableList());
            });
    }

    private ModuleAssembly Retire(ModuleOutcome outcome, string? headCommit)
    {
        var spec = outcome.Plan.Fetch!;
        var entry = outcome.Entry with
        {
            Status = ModuleAssemblyStatus.Retired,
            Pin = MaterializationPin.None,
            Error = "retired, not verifiable: "
                    + (spec.FolderFilter is null
                        ? $"'{spec.Subdirectory ?? outcome.Entry.ModuleId}' no longer exists"
                        : $"folder '{spec.FolderFilter}/' no longer exists")
                    + $" in '{spec.RepositoryUrl}' — absent at '{spec.GitRef}'"
                    + (string.Equals(spec.GitRef, HeadRef, StringComparison.Ordinal)
                        ? ""
                        : $" and at '{HeadRef}'")
                    + (headCommit is null ? "" : $" ({headCommit})")
                    + ". Its content can never be re-materialised, so it is reported and does not "
                    + "fail the verification.",
        };
        options.Output.WriteLine($"  --  {entry.ModuleId}: {entry.Error}");
        return entry;
    }

    /// <summary>
    /// The module's file set, module-root-relative. A GitSync fetch already returns
    /// subdirectory-relative paths; a package fetch goes through
    /// <see cref="NodeRepoPackageSource.FetchPackageFiles"/> against the ALREADY-fetched snapshot
    /// (the same in-memory-snapshot pattern <c>mw-plugin-test</c> uses) — inheriting its
    /// binary-preservation semantics — and strips the package-folder prefix.
    /// </summary>
    private static IObservable<IReadOnlyList<RepoFile>> SelectModuleFiles(
        FetchSpec spec, RepoSnapshot snapshot)
    {
        if (spec.FolderFilter is null)
            return Observable.Return<IReadOnlyList<RepoFile>>(
                snapshot.Files.ToImmutableList());

        var source = new NodeRepoPackageSource(
            (_, _, _, _) => Observable.Return(snapshot), repoUrl: spec.RepositoryUrl);
        var prefix = spec.FolderFilter + "/";
        return source
            .FetchPackageFiles(new PackageManifest { Id = spec.FolderFilter }, spec.GitRef)
            .Select(files => (IReadOnlyList<RepoFile>)files
                .Select(file => new RepoFile(
                    file.RelativePath[prefix.Length..], file.Content, file.Binary))
                .ToImmutableList());
    }

    private (ModuleAssembly Entry, ModuleAssembly? Failed) VerifyModuleVersion(
        ModulePlan plan, FetchSpec spec, IReadOnlyList<RepoFile> files, ModuleAssembly baseline)
    {
        var recorded = NullIfBlank(plan.Module.Package?.ModuleVersion);
        var sidecar = files.FirstOrDefault(file => string.Equals(
            file.Path, ModuleManifest.FileName, StringComparison.OrdinalIgnoreCase));
        var fetched = sidecar is null
            ? null
            : ModuleManifest.TryParse(sidecar.Content, logger)?.ModuleVersion;
        var matches = recorded is not null && fetched is not null
            ? string.Equals(recorded, fetched, StringComparison.Ordinal)
            : (bool?)null;

        var entry = baseline with
        {
            Pin = spec.Pin,
            RecordedModuleVersion = recorded,
            FetchedModuleVersion = fetched,
            ModuleVersionMatches = matches,
        };

        if (!spec.RequireModuleVersionMatch)
            return (entry, null);
        if (matches == true)
            // An exact commit that proved itself stays an exact commit — the stronger pin.
            return (spec.Pin == MaterializationPin.ExactCommit
                ? entry
                : entry with { Pin = MaterializationPin.VerifiedModuleVersion }, null);

        // The INSTALL RECORD's own commit (MeshWeaver#3848): the commit does not move, so no flag
        // can excuse a tree that is not the recorded identity — the installed content diverges
        // from the commit it claims to have come from.
        if (spec.Pin == MaterializationPin.ExactCommit)
            return (entry, entry with
            {
                Status = ModuleAssemblyStatus.Failed,
                Error = fetched is null
                    ? $"the install record names commit '{spec.GitRef}' and moduleVersion "
                      + $"'{recorded}', but the tree at that commit ships no readable "
                      + "manifest.lock — the installed content cannot be proven to be that commit's."
                    : $"moduleVersion mismatch at the recorded commit: the install record pins "
                      + $"'{recorded}' but the tree at '{spec.GitRef}' carries '{fetched}' — the "
                      + "installed content diverges from the commit it was recorded at.",
            });

        // The recorded identity is a content hash and the fetched tree cannot prove it holds it.
        // Under the explicit moving flag the caller accepts unpinned input — stamped as such;
        // otherwise this materialisation would NOT be the recorded input, so it is a failure.
        if (options.AllowMoving)
            return (entry with { Pin = MaterializationPin.Moving }, null);
        return (entry, entry with
        {
            Status = ModuleAssemblyStatus.Failed,
            Error = fetched is null
                ? $"the install record pins moduleVersion '{recorded}', but the tree fetched at "
                  + $"'{spec.GitRef}' ships no readable manifest.lock — the materialisation "
                  + "cannot be proven to be the recorded input. Pass --allow-moving to accept "
                  + "unproven content."
                : $"moduleVersion mismatch: the install record pins '{recorded}' but the tree "
                  + $"fetched at '{spec.GitRef}' carries '{fetched}' — the ref has moved past "
                  + "the recorded install. Pass --allow-moving to accept the moved content.",
        });
    }

    // ══════════════════════════════════════════════════════════════════════════
    //  Disk — blocking leaves, on the file pool
    // ══════════════════════════════════════════════════════════════════════════

    private sealed record WrittenModule(string ContentHash, bool DeclaresRoot);

    /// <summary>
    /// Writes one module's files into the work root — one write per file, so the pool's token is
    /// checked before each: a drain at teardown stops the loop at the next file instead of waiting
    /// out the whole tree. A cancelled write leaves a partial tree in the WORK root only, which the
    /// assembly never reports as materialised (the cancel faults the leaf).
    /// </summary>
    private static WrittenModule WriteModule(
        string workRoot, string moduleId, IReadOnlyList<RepoFile> files, CancellationToken cancellationToken)
    {
        var moduleRoot = Path.Combine(Path.GetFullPath(workRoot), moduleId);
        Directory.CreateDirectory(moduleRoot);
        var manifest = new StringBuilder();
        var declaresRoot = false;
        foreach (var file in files.OrderBy(f => f.Path, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = file.Bytes;
            var full = Path.Combine(moduleRoot,
                file.Path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, bytes);
            manifest.Append(file.Path).Append('\0')
                .Append(Convert.ToHexStringLower(SHA256.HashData(bytes))).Append('\n');
            declaresRoot |= string.Equals(file.Path, "index.json", StringComparison.OrdinalIgnoreCase);
        }
        var contentHash = Convert.ToHexStringLower(
            SHA256.HashData(Utf8NoBom.GetBytes(manifest.ToString())));
        return new WrittenModule(contentHash, declaresRoot);
    }

    /// <summary>Writes the manifest (also on refusal — the manifest documents WHY nothing was
    /// materialised) and emits the report.</summary>
    private IObservable<ComboAssemblyReport> Finish(string workRoot, ComboAssemblyReport report) =>
        // atomic-blocking-leaf: one CreateDirectory and one WriteAllText of the manifest, no step boundary
        filePool.InvokeBlocking(_ =>
        {
            var root = Path.GetFullPath(workRoot);
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, ManifestFileName),
                JsonSerializer.Serialize(report, Json), Utf8NoBom);
            return report;
        });

    // ══════════════════════════════════════════════════════════════════════════
    //  Small pure helpers
    // ══════════════════════════════════════════════════════════════════════════

    private static ModuleAssembly Entry(ModuleCoordinate module) => new()
    {
        ModuleId = module.ModuleId,
        Fidelity = module.Fidelity,
        RepositoryUrl = module.RepositoryUrl,
        RequestedRef = module.ProvenanceRef,
        RecordedModuleVersion = NullIfBlank(module.Package?.ModuleVersion),
    };

    /// <summary>A 40- or 64-character hex string — mirrors
    /// <see cref="ModuleCoordinate"/>'s classification of exact refs.</summary>
    private static bool LooksLikeCommitSha(string value) =>
        value is { Length: 40 or 64 } && value.All(char.IsAsciiHexDigit);

    private static string? InvalidModuleIdReason(string moduleId) =>
        string.IsNullOrWhiteSpace(moduleId) ? "empty"
        : moduleId is "." or ".." ? "path traversal"
        : moduleId.Contains('/') || moduleId.Contains('\\') ? "contains a path separator"
        : moduleId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ? "invalid characters"
        : null;

    private static string? InvalidPathReason(string relativePath) =>
        string.IsNullOrWhiteSpace(relativePath) ? "empty path"
        : Path.IsPathRooted(relativePath) ? $"rooted path '{relativePath}'"
        : relativePath.Contains('\\') ? $"backslash in '{relativePath}'"
        : relativePath.Split('/').Any(segment => segment is "" or "." or "..")
            ? $"traversal in '{relativePath}'"
        : null;

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;
}
