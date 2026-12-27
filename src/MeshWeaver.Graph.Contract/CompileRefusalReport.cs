using System.Security.Cryptography;
using System.Text;

namespace MeshWeaver.Graph;

/// <summary>
/// What a compile watcher's refusal record tells instance telemetry about itself: the CAUSE and a digest of
/// the package, and nothing else (<c>Doc/Architecture/InstanceTelemetry</c>).
///
/// <para>An error digest carries a log template and never a logged value, so an instance nobody can read
/// reported "a type is parked" hundreds of times without saying which package or why (MeshWeaver#9037).
/// The logged path and reason cannot be shipped: a partition can be a person's home or a client's space, and
/// the reason can quote an exception. The watcher therefore states the shippable part itself, in the record's
/// event name: one of the causes below, and eight hex digits of the package id's hash. Whoever holds the
/// package list finds the package; nobody reads a name out of the digest.</para>
/// </summary>
public static class CompileRefusalReport
{
    /// <summary>What the event name of a refusal record starts with.</summary>
    public const string EventNamePrefix = "MeshWeaver.CompileRefusal:";

    /// <summary>The type set of the process is closed; no database NodeType is a type there.</summary>
    public const string ClosedTypeSet = "closed-type-set";

    /// <summary>The mesh runs prebuilt assemblies only, and none landed for the type.</summary>
    public const string PrebuiltRequired = "prebuilt-required";

    /// <summary>A module's content, and no bundle for the running build names the type.</summary>
    public const string NoBundleForThisBuild = "no-bundle-for-this-build";

    /// <summary>A module's content, and the bundle that names the type was declined.</summary>
    public const string BundleDeclined = "bundle-declined";

    /// <summary>The package declares a module version, and no install record names it.</summary>
    public const string NoInstallRecord = "no-install-record";

    /// <summary>Whether the type is a module's is unknown: not every bundle could be read.</summary>
    public const string BundlesNotAllRead = "membership-unknown-bundles-not-all-read";

    /// <summary>Whether the type is a module's is unknown: the bundle search timed out.</summary>
    public const string BundleSearchTimedOut = "membership-unknown-bundle-search-timed-out";

    /// <summary>Whether the type is a module's is unknown: the bundle search faulted.</summary>
    public const string BundleSearchFaulted = "membership-unknown-bundle-search-faulted";

    private static readonly string[] Causes =
    [
        ClosedTypeSet, PrebuiltRequired, NoBundleForThisBuild, BundleDeclined, NoInstallRecord,
        BundlesNotAllRead, BundleSearchTimedOut, BundleSearchFaulted,
    ];

    private const int DigestLength = 8;

    /// <summary>The event name of a refusal of a type of <paramref name="package"/> for <paramref name="cause"/>.</summary>
    /// <param name="cause">One of the causes this class names.</param>
    /// <param name="package">The partition the type belongs to.</param>
    public static string EventNameOf(string cause, string package) =>
        $"{EventNamePrefix}{cause}:{DigestOf(package)}";

    /// <summary>The first eight hex digits of the SHA-256 of the package id in lower case.</summary>
    /// <param name="package">A package id, which is the partition its types live in.</param>
    public static string DigestOf(string package) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(package.ToLowerInvariant())))[..DigestLength];

    /// <summary>The cause and the package digest an event name states.</summary>
    /// <param name="eventName">The event name of a log record.</param>
    /// <returns>Both, or null when the event name is not exactly of this form.</returns>
    public static (string Cause, string PackageDigest)? Read(string? eventName) =>
        eventName is not null
        && eventName.StartsWith(EventNamePrefix, StringComparison.Ordinal)
        && eventName[EventNamePrefix.Length..].Split(':') is [var cause, { Length: DigestLength } digest]
        && Causes.Contains(cause, StringComparer.Ordinal)
        && digest.All(char.IsAsciiHexDigitLower)
            ? (cause, digest)
            : null;
}
