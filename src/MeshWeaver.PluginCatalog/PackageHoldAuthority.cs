using MeshWeaver.Mesh;
using MeshWeaver.Plugin.Packaging;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// Which update pass may state, replace or end the hold note of an install record — ONE comparison of
/// versions for every pass, so two passes that list different versions of one package cannot undo each
/// other.
///
/// <para>🚨 <b>What it ends.</b> The registry pass and the pass over the watched repository reconcile
/// the same record. While one listed the installed version and the other a different one, the first
/// cleared <see cref="PackageManifest.HeldUpdate"/> ("the hold named another candidate") and the second
/// stamped it again, on every pass, for as long as both ran. Each write is a new stored version of the
/// record, and the record carries the package's whole file list.</para>
///
/// <list type="number">
///   <item>A version OLDER than the installed one is not an update a sync source still owes: no such hold
///     is stamped for it, and a note that names an older version is stale for every pass. (A platform or
///     dependency floor is stated for the listed version whatever its number, as before.)</item>
///   <item>A note that names a version at least as new as the installed one belongs to the pass that
///     listed that version (<see cref="PackageManifest.HeldFrom"/>). Another pass whose own listing is
///     older neither replaces nor ends it; the pass that stated it does, when its listing changes.</item>
/// </list>
///
/// <para><b>When the pass that stated a note no longer runs</b> (its repository is not watched any more)
/// nothing withdraws the note on its behalf. It ends when the version it names, or a newer one, is
/// installed, or when a remaining pass lists a version newer than the one it names: that pass then
/// replaces it. Until then the record names the newest version this instance was ever offered and did
/// not get.</para>
///
/// <para>A version that is not an ordered one (a commit, a content hash) says nothing about older or
/// newer, and a note without an owner was written before the field existed: both keep the earlier
/// behaviour, in which any pass may write.</para>
/// </summary>
internal static class PackageHoldAuthority
{
    private const string Prefix = "held: ";

    /// <summary>The name a pass states its holds under: the origin it is bound to, else its source's.</summary>
    /// <param name="binding">The pass's origin binding, or null for the registry pass.</param>
    /// <param name="source">The source the pass lists.</param>
    public static string PassOf(InstallOriginBinding? binding, IPackageSource source) =>
        binding?.Origin ?? InstallOrigin.Of(source) ?? "registry";

    /// <summary>Whether <paramref name="candidate"/> is an older version than <paramref name="record"/> says is installed.</summary>
    /// <param name="record">The install record.</param>
    /// <param name="candidate">The listed package.</param>
    public static bool IsOlderThanInstalled(PackageManifest record, PackageManifest candidate) =>
        Compare(PackagePlatformFloorGate.RecordVersionOf(candidate), PackagePlatformFloorGate.RecordVersionOf(record)) < 0;

    /// <summary>
    /// Whether taking <paramref name="candidate"/> would step the installed package back (pure). Unlike
    /// <see cref="IsOlderThanInstalled"/>, which only words a hold, this decides whether an update is taken,
    /// so like is compared with like: a listing that states no released version names only the declared series
    /// (<c>4.22.0</c>), and that is compared with the declared series, never with the installed release
    /// (<c>4.22.7</c>) it may well be newer than. Not ordered or not comparable is false.
    /// </summary>
    /// <param name="record">The install record.</param>
    /// <param name="candidate">The listed package.</param>
    public static bool StepsBack(PackageManifest record, PackageManifest candidate) =>
        string.IsNullOrWhiteSpace(candidate.ReleasedVersion)
            ? Compare(candidate.Version, record.Version) < 0
            : IsOlderThanInstalled(record, candidate);

    /// <summary>Whether the record's note names a version older than the installed one: no pass holds that.</summary>
    /// <param name="record">The install record.</param>
    public static bool IsStale(PackageManifest record) =>
        Compare(HeldVersionOf(record.HeldUpdate), PackagePlatformFloorGate.RecordVersionOf(record)) < 0;

    /// <summary>Whether the note belongs to ANOTHER pass that listed a version at least as new as
    /// <paramref name="candidate"/>, so this pass leaves it as it stands.</summary>
    /// <param name="record">The install record.</param>
    /// <param name="candidate">The package this pass lists.</param>
    /// <param name="pass">This pass (<see cref="PassOf"/>), or null for a person's click, which no note blocks.</param>
    public static bool AnotherPassHolds(PackageManifest record, PackageManifest candidate, string? pass) =>
        pass is not null
        && !string.IsNullOrEmpty(record.HeldFrom)
        && !string.Equals(record.HeldFrom, pass, StringComparison.Ordinal)
        && !IsStale(record)
        && Compare(HeldVersionOf(record.HeldUpdate), PackagePlatformFloorGate.RecordVersionOf(candidate)) >= 0;

    /// <summary>Whether this pass may state a sync hold for <paramref name="candidate"/> on the record.</summary>
    /// <param name="record">The install record.</param>
    /// <param name="candidate">The package this pass lists.</param>
    /// <param name="pass">This pass (<see cref="PassOf"/>).</param>
    public static bool MayHold(PackageManifest record, PackageManifest candidate, string pass) =>
        !IsOlderThanInstalled(record, candidate) && !AnotherPassHolds(record, candidate, pass);

    /// <summary>The record without its hold note (pure).</summary>
    /// <param name="record">The install record.</param>
    public static PackageManifest WithoutHold(PackageManifest record) => record with
    {
        HeldUpdate = null,
        HeldUpdateDispatch = null,
        HeldUpdateDispatchedAt = null,
        HeldSince = null,
        HeldFrom = null,
    };

    /// <summary>The version a hold note names — every hold sentence starts <c>"held: {version} "</c>.</summary>
    /// <param name="heldUpdate">The note, or null.</param>
    internal static string? HeldVersionOf(string? heldUpdate)
    {
        if (heldUpdate is null || !heldUpdate.StartsWith(Prefix, StringComparison.Ordinal))
            return null;
        var rest = heldUpdate[Prefix.Length..];
        var end = rest.IndexOf(' ');
        return end < 0 ? rest : rest[..end];
    }

    /// <summary>The order of two versions, or null when either is not an ordered one. A null result
    /// answers false to every comparison, which is "not established".</summary>
    private static int? Compare(string? left, string? right) =>
        left is not null && right is not null
        && PackagePlatformFloorGate.IsOrderedVersion(left) && PackagePlatformFloorGate.IsOrderedVersion(right)
            ? NuGetVersionComparer.Instance.Compare(left, right)
            : null;
}
