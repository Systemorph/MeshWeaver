using MeshWeaver.Mesh;
using Orleans.Metadata;
using Orleans.Runtime;

namespace MeshWeaver.Hosting.Orleans;

/// <summary>
/// Publishes the platform build a silo runs in that silo's GRAIN MANIFEST, on the grain type it marks
/// (MeshWeaver#8765), so a peer can tell which build every silo of the cluster runs — the one fact
/// Orleans membership does not carry.
///
/// <para><b>Why the grain manifest.</b> Every silo already exchanges it with every other, across platform
/// generations (<c>CrossGenerationManifestExchangeTest</c>, #6189), and a peer reads it synchronously from
/// <see cref="IClusterManifestProvider.Current"/>. Orleans' own silo metadata would need a second
/// exchange that a silo of an older build cannot answer, and the fetch failure is logged at Error by
/// every new silo for every old one, through the whole roll the information exists to serve.</para>
///
/// <para>The value is <see cref="PlatformBuildInfo.PlatformVersion"/> as the process reports it, build
/// metadata included, so two images of one version number still read as two builds. A silo of a build
/// without this attribute publishes nothing, and its readers treat it as an unknown build.</para>
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class PlatformBuildGrainPropertyAttribute : Attribute, IGrainPropertiesProviderAttribute
{
    /// <summary>The grain-property key the build is published under.</summary>
    public const string Key = "meshweaver.platform-build";

    /// <inheritdoc />
    public void Populate(IServiceProvider services, Type grainClass, GrainType grainType, Dictionary<string, string> properties) =>
        properties[Key] = PlatformBuildInfo.PlatformVersion;

    /// <summary>
    /// The build <paramref name="silo"/> published for <paramref name="grainType"/> in
    /// <paramref name="manifest"/>, or <c>null</c> when the manifest holds none (a silo of an older build,
    /// or one whose manifest has not arrived yet). Pure.
    /// </summary>
    /// <param name="manifest">The cluster manifest.</param>
    /// <param name="silo">The silo asked about.</param>
    /// <param name="grainType">The marked grain type.</param>
    /// <returns>The build, or <c>null</c>.</returns>
    public static string? BuildOf(ClusterManifest? manifest, SiloAddress silo, GrainType grainType) =>
        manifest is not null
        && manifest.Silos.TryGetValue(silo, out var siloManifest)
        && siloManifest.Grains.TryGetValue(grainType, out var grain)
        && grain.Properties.TryGetValue(Key, out var build)
        && !string.IsNullOrWhiteSpace(build)
            ? build
            : null;
}
