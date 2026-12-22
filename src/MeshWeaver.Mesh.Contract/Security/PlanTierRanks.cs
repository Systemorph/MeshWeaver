using System.Collections.Immutable;

namespace MeshWeaver.Mesh.Security;

/// <summary>
/// The subscription-plan ladder as the REGISTRY reads it — which plan ids exist, how they rank
/// (cheap → capable), and which of them are all-access — and the ONE coverage rule a plan-scoped
/// <see cref="PluginGrantEntry"/> is decided by.
///
/// <para>The ladder is DATA, not code: the Store seeds one <c>Store/Tier</c> node per plan under
/// <c>Admin/Tiers/{id}</c> (rank on <c>content.rank</c>, all-access on <c>content.allAccess</c>),
/// so an operator's re-pricing or a new plan survives every redeploy and this record is only a
/// snapshot of those nodes (<c>PlanTierLadder</c> in <c>MeshWeaver.PluginCatalog</c> reads them).
/// The platform therefore carries no copy of the Store's <c>PlanTiers</c> table to drift from.</para>
///
/// <para><b>The rule.</b> A grant entry that names a plan licenses exactly the packages that plan
/// covers: the package's declared tier must rank at or below the plan's, unless the plan is
/// all-access (the dedicated instance's "no limit on packages") — or the package is one of the plan's
/// declared MEMBERS (<see cref="Members"/>, <c>content.members</c> on the tier node): a plan that ranks
/// low but names a few higher-tier packages it includes, by id (the self-hosting plan: free, plus
/// Hosting and the harnesses a self-hoster needs, never the rest of Pro). A member is covered by its
/// plan whatever its tier, and by nothing else that the rank rule would not already cover. An entry naming NO plan licenses
/// every tier — today's semantics, unchanged. Two deliberate asymmetries with the Store's
/// user-facing rule (<c>SubscriptionFact.Covers</c>):</para>
/// <list type="bullet">
///   <item><description>A package that declares NO tier is the platform BASELINE (Store, Agents,
///     Skills, Essentials) and is covered by every plan — rank 0. For a person buying a package
///     "no tier" means "not sold under a plan"; for an instance replicating the registry it means
///     "ships with the platform", and a plan-scoped instance without the Store is not a smaller
///     portal, it is a broken one.</description></item>
///   <item><description>An UNKNOWN id fails closed on BOTH sides: a plan the ladder does not know
///     licenses nothing, and a package tier the ladder does not know is covered by nothing. A typo
///     must never widen a licence.</description></item>
/// </list>
/// </summary>
/// <param name="Ranks">Plan id → rank, case-insensitive.</param>
/// <param name="AllAccess">The plan ids that cover every package regardless of rank.</param>
public sealed record PlanTierRanks(
    ImmutableDictionary<string, int> Ranks,
    ImmutableHashSet<string> AllAccess)
{
    /// <summary>No ladder at all: every plan-scoped entry licenses nothing (fail closed) while
    /// plan-less entries are unaffected — what a registry without Store tier nodes, or one whose
    /// tier read failed, decides with.</summary>
    public static readonly PlanTierRanks Empty = new(
        ImmutableDictionary.Create<string, int>(StringComparer.OrdinalIgnoreCase),
        ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// The packages each plan includes BY NAME beside its rank — plan id → package ids, both matched
    /// case-insensitively. Empty for every plan that declares none, which is every plan but a member-list
    /// plan; a plan's members never widen any other plan.
    /// </summary>
    public ImmutableDictionary<string, ImmutableHashSet<string>> Members { get; init; } =
        ImmutableDictionary.Create<string, ImmutableHashSet<string>>(StringComparer.OrdinalIgnoreCase);

    /// <summary>This ladder with <paramref name="members"/> as its plans' member lists (a plan's ids are
    /// trimmed, blanks dropped; a plan named twice unions its lists). Pure.</summary>
    public PlanTierRanks WithMembers(IEnumerable<(string Plan, IEnumerable<string> Packages)> members)
    {
        var builder = ImmutableDictionary.CreateBuilder<string, ImmutableHashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (plan, packages) in members)
        {
            var key = Canonical(plan);
            if (key.Length == 0)
                continue;
            var ids = packages.Select(p => (p ?? "").Trim()).Where(p => p.Length > 0);
            builder[key] = builder.TryGetValue(key, out var existing)
                ? existing.Union(ids)
                : ImmutableHashSet.CreateRange(StringComparer.OrdinalIgnoreCase, ids);
        }
        return this with { Members = builder.ToImmutable() };
    }

    /// <summary>
    /// The packages each plan declares as its first-setup defaults (<c>content.defaultPackages</c> on the
    /// tier node), in the declared order. What a setup wizard ticks; it licenses nothing.
    /// </summary>
    public ImmutableDictionary<string, ImmutableList<string>> DefaultPackages { get; init; } =
        ImmutableDictionary.Create<string, ImmutableList<string>>(StringComparer.OrdinalIgnoreCase);

    /// <summary>This ladder with <paramref name="defaults"/> as its plans' first-setup defaults: ids are
    /// trimmed, blanks and repeats dropped, the order kept. Pure.</summary>
    /// <param name="defaults">Each plan's declared default package ids.</param>
    public PlanTierRanks WithDefaultPackages(IEnumerable<(string Plan, IEnumerable<string> Packages)> defaults)
    {
        var builder = ImmutableDictionary.CreateBuilder<string, ImmutableList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (plan, packages) in defaults)
            if (Canonical(plan) is { Length: > 0 } key)
                builder[key] = (builder.GetValueOrDefault(key) ?? [])
                    .Concat(packages.Select(p => (p ?? "").Trim()).Where(p => p.Length > 0))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToImmutableList();
        return this with { DefaultPackages = builder.ToImmutable() };
    }

    /// <summary>The first-setup defaults of an instance on <paramref name="instancePlan"/> (blank =
    /// <see cref="BaselinePlan"/>); empty when that plan declares none. Pure.</summary>
    /// <param name="instancePlan">The plan on the instance record.</param>
    public ImmutableList<string> DefaultPackagesOf(string? instancePlan) =>
        DefaultPackages.GetValueOrDefault(
            string.IsNullOrWhiteSpace(instancePlan) ? BaselinePlan : Canonical(instancePlan) ?? "") ?? [];

    /// <summary>
    /// Whether <paramref name="packageId"/> is a declared member of <paramref name="plan"/>. Pure. The plan id is
    /// read through <see cref="Canonical"/>, so a RETIRED id resolves to its successor's members exactly as it
    /// resolves to the successor's rank. Both coverage overloads honour members only for a plan the ladder RANKS
    /// (a member list on an unranked plan licenses nothing, like the plan itself).
    /// </summary>
    public bool IsMember(string? plan, string? packageId) =>
        !string.IsNullOrWhiteSpace(packageId)
        && Canonical(plan) is { Length: > 0 } key
        && Members.TryGetValue(key, out var ids)
        && ids.Contains(packageId.Trim());

    /// <summary>The rank a package with NO declared tier is read at — the platform baseline.</summary>
    public const int BaselineRank = 0;

    /// <summary>Builds a ladder from <c>(id, rank, allAccess)</c> rows — the tier nodes, or a test's
    /// literal. Ids are trimmed and matched case-insensitively; a blank id is skipped, and so is a
    /// RETIRED id (<see cref="RetiredPlans"/>) — its successor's own row ranks it.</summary>
    public static PlanTierRanks From(IEnumerable<(string Id, int Rank, bool AllAccess)> plans)
    {
        var ranks = ImmutableDictionary.CreateBuilder<string, int>(StringComparer.OrdinalIgnoreCase);
        var allAccess = ImmutableHashSet.CreateBuilder<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, rank, isAllAccess) in plans)
        {
            // A tier node still carrying a RETIRED id is not a second definition of its successor:
            // the successor's own node ranks it, and letting the retired node's rank overwrite it
            // would make the ladder depend on enumeration order.
            if (SuccessorOf(id) is not null)
                continue;
            var key = Canonical(id);
            if (key.Length == 0)
                continue;
            ranks[key] = rank;
            if (isAllAccess)
                allAccess.Add(key);
        }
        return new PlanTierRanks(ranks.ToImmutable(), allAccess.ToImmutable());
    }

    /// <summary>The plan ids this ladder knows, cheapest first — what a form offers.</summary>
    public IReadOnlyList<string> Ids =>
        Ranks.OrderBy(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => kv.Key).ToList();

    /// <summary>The rank of <paramref name="tier"/>, or null when the id is blank or unknown.</summary>
    public int? RankOf(string? tier) =>
        Canonical(tier) is { Length: > 0 } key && Ranks.TryGetValue(key, out var rank) ? rank : null;

    /// <summary>Whether <paramref name="tier"/> is an all-access plan.</summary>
    public bool IsAllAccess(string? tier) =>
        Canonical(tier) is { Length: > 0 } key && AllAccess.Contains(key);

    /// <summary>
    /// Whether a grant entry scoped to <paramref name="planTier"/> covers a package declaring
    /// <paramref name="packageTier"/> — the rule in the type remarks, pure.
    /// </summary>
    public bool Covers(string? planTier, string? packageTier, string? packageId) =>
        Covers(planTier, packageTier)
        || (!string.IsNullOrWhiteSpace(planTier) && RankOf(planTier) is not null && IsMember(planTier, packageId));

    /// <summary>
    /// The rank rule alone — <see cref="Covers(string?, string?, string?)"/> for a caller that knows no
    /// package id, so a plan's members are NOT considered. Every registry surface passes the id.
    /// </summary>
    public bool Covers(string? planTier, string? packageTier)
    {
        if (string.IsNullOrWhiteSpace(planTier))
            return true;                                   // no plan on the entry: every tier
        if (RankOf(planTier) is not { } plan)
            return false;                                  // unknown plan licenses nothing
        if (IsAllAccess(planTier))
            return true;
        if (string.IsNullOrWhiteSpace(packageTier))
            return BaselineRank <= plan;                   // baseline package: rank 0
        return RankOf(packageTier) is { } package && package <= plan;
    }

    /// <summary>
    /// The plan an instance stands on when its record names none — the free tier. The one id the
    /// rule below understands WITHOUT a ladder: a registry that seeds no tier nodes (a local
    /// self-registry, the e2e stub) still serves its free and untiered packages, and refuses every
    /// paid tier, because "free" ranks at the baseline by definition.
    /// </summary>
    public const string BaselinePlan = "free";

    /// <summary>
    /// Whether an INSTANCE on <paramref name="instancePlan"/> may pull a package declaring
    /// <paramref name="packageTier"/> — the licence rule every registry surface decides with
    /// (#2804). This is <see cref="Covers(string?, string?, string?)"/> with the one difference that closes the hole: a
    /// blank plan is never "every tier", it is <see cref="BaselinePlan"/>. Everything else is the
    /// ladder rule — an all-access plan covers everything, an unknown plan or an unknown package
    /// tier licenses nothing, a package with no tier is the platform baseline.
    /// </summary>
    /// <param name="instancePlan">The plan on the instance record; blank = the baseline.</param>
    /// <param name="packageTier">The package's declared tier; blank = baseline.</param>
    /// <remarks>
    /// An instance plan the ladder does not know reads as the BASELINE — free and untiered
    /// packages, nothing above. That is the fail-closed direction for a plan (a typo, or a plan
    /// this registry has not seeded, can never widen a licence) without turning it into an outage:
    /// "nothing at all, not even the Store" is not a safer answer than "free", it is a broken
    /// portal. A package tier the ladder does not know is still covered by nothing.
    /// <para>🚨 Deciding at the baseline is never SILENT: this method is pure, so the surfaces that
    /// call it name the stored id — the registry logs it per resolved instance and a plan-tier
    /// refusal carries it (<see cref="IsUnknownPlan"/>, #5894). A RETIRED id is not unknown: it
    /// resolves to its successor (<see cref="RetiredPlans"/>).</para>
    /// </remarks>
    public bool CoversInstance(string? instancePlan, string? packageTier, string? packageId) =>
        CoversInstance(instancePlan, packageTier)
        || (Canonical(instancePlan) is { Length: > 0 } named && RankOf(named) is not null && IsMember(named, packageId));

    /// <summary>
    /// The rank rule alone — <see cref="CoversInstance(string?, string?, string?)"/> for a caller that
    /// knows no package id, so a plan's members are NOT considered. Every registry surface passes the id.
    /// </summary>
    public bool CoversInstance(string? instancePlan, string? packageTier)
    {
        var plan = Canonical(instancePlan) is { Length: > 0 } named ? named : BaselinePlan;
        if (IsAllAccess(plan))
            return true;
        var planRank = RankOf(plan) ?? BaselineRank;       // unknown or unladdered plan: the baseline
        var package = Canonical(packageTier);
        if (package.Length == 0 || package == BaselinePlan)
            return BaselineRank <= planRank;               // a baseline package, ladder or not
        return RankOf(package) is { } packageRank && packageRank <= planRank;
    }

    /// <summary>
    /// The plan a grant entry actually decides with: the instance's plan, NARROWED by the entry's
    /// own cap when it names one. A cap can only lower the plan — it is how an admin licenses a
    /// pro instance's access to one source at the free level — and it can never raise it, which
    /// is what made <c>Plugins/*@pro</c> on a free instance a licence the instance never bought.
    /// A blank cap is no cap; an unknown cap, like an unknown plan, reads as the baseline — the
    /// narrowest level there is (<see cref="CoversInstance(string?, string?, string?)"/>).
    /// </summary>
    public string? Narrower(string? instancePlan, string? cap)
    {
        var capId = Canonical(cap);
        if (capId.Length == 0)
            return instancePlan;
        var plan = Canonical(instancePlan) is { Length: > 0 } named ? named : BaselinePlan;
        if (IsAllAccess(capId))
            return plan;                                   // an all-access cap caps nothing
        if (IsAllAccess(plan))
            return capId;
        var planRank = RankOf(plan) ?? BaselineRank;
        var capRank = RankOf(capId) ?? BaselineRank;
        return capRank < planRank ? capId : plan;
    }

    /// <summary>
    /// 🚨 RETIRED plan ids and the plan each one now IS — an explicit, closed table of renames,
    /// never a fallback. A plan id that was once seeded and stamped on records, then renamed, must
    /// keep resolving to its successor: otherwise every record still carrying it reads as an
    /// UNKNOWN plan, which decides at the baseline (<see cref="CoversInstance(string?, string?, string?)"/>) and silently
    /// strips the instance of everything it paid for (#5894 — <c>sme</c> was renamed to
    /// <c>dedicated</c> in the licence documents only, its tier node was deleted, and a dedicated
    /// instance was refused 18 packages as <c>free</c>).
    ///
    /// <para>This is NOT how an unknown id is handled. An id absent from both this table and the
    /// ladder stays unknown — <see cref="IsUnknownPlan"/> names it, and the registry logs it on
    /// every decision taken for that instance. Add an entry here only for a plan that was RENAMED,
    /// with the successor the business decided on; a plan that was withdrawn has no successor and
    /// does not belong here.</para>
    /// </summary>
    public static readonly ImmutableDictionary<string, string> RetiredPlans =
        ImmutableDictionary.CreateRange(StringComparer.OrdinalIgnoreCase, new[]
        {
            // Renamed in the licence documents (MeshWeaver.Plugins 997898990); the maintainer
            // decided the stored id maps to its successor (#5894).
            KeyValuePair.Create("sme", "dedicated"),
        });

    /// <summary>
    /// The successor of <paramref name="tier"/> when it is a RETIRED plan id
    /// (<see cref="RetiredPlans"/>), otherwise null. What a surface reports when it reads a record
    /// that still stores the old id, so the rename is visible rather than silent.
    /// </summary>
    public static string? SuccessorOf(string? tier) =>
        RetiredPlans.TryGetValue(Lower(tier), out var successor) ? successor : null;

    /// <summary>
    /// Whether <paramref name="plan"/> — an instance record's plan — is UNKNOWN to this ladder:
    /// non-blank, not the baseline, not a retired id, and ranked by no tier node. Such a plan is
    /// decided at the baseline (fail closed, <see cref="CoversInstance(string?, string?, string?)"/>), and that decision must
    /// never be silent: every surface that takes it names the stored id.
    /// </summary>
    public bool IsUnknownPlan(string? plan)
    {
        var id = Canonical(plan);
        return id.Length > 0 && id != BaselinePlan && RankOf(id) is null && !IsAllAccess(id);
    }

    /// <summary>The comparison form of a plan id — trimmed, lower-case, a RETIRED id replaced by its
    /// successor (<see cref="RetiredPlans"/>); empty for blank.</summary>
    public static string Canonical(string? tier)
    {
        var id = Lower(tier);
        return RetiredPlans.TryGetValue(id, out var successor) ? successor : id;
    }

    private static string Lower(string? tier) => (tier ?? "").Trim().ToLowerInvariant();
}
