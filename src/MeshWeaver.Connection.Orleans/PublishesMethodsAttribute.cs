using System.Reflection;
using Orleans.Metadata;
using Orleans.Runtime;

namespace MeshWeaver.Connection.Orleans;

/// <summary>
/// Publishes which methods of the marked grain interface a silo's build has, in that silo's cluster
/// manifest (#10454), so a caller can tell BEFORE it sends whether the silo can decode the call.
///
/// <para><b>Why.</b> A rolling update runs two builds in one cluster. A call to a method the older build
/// does not have fails there with <c>Unable to resolve type alias</c>, logged at Error by the older silo
/// for every call. The rule is that a silo never sends a request the previous build cannot decode
/// (<c>Doc/Architecture/RollingUpdateBuildTolerance</c>, #6189). A method added to an interface with this
/// attribute keeps the rule without waiting a release: the caller asks <see cref="Has"/> first.</para>
///
/// <para>A silo whose build has no such attribute, or whose manifest has not arrived yet, publishes
/// nothing and counts as NOT having the method. A changed parameter list is a different method, exactly
/// as it is on the wire.</para>
/// </summary>
[AttributeUsage(AttributeTargets.Interface, Inherited = false)]
public sealed class PublishesMethodsAttribute : Attribute, IGrainInterfacePropertiesProviderAttribute
{
    /// <summary>The interface-property key the methods are published under.</summary>
    public const string Key = "meshweaver.methods";

    private const char Separator = ';';

    /// <inheritdoc />
    public void Populate(IServiceProvider services, Type interfaceType, Dictionary<string, string> properties) =>
        properties[Key] = string.Join(Separator,
            interfaceType.GetMethods().Select(SignatureOf).Order(StringComparer.Ordinal));

    /// <summary>Whether <paramref name="silo"/> published <paramref name="method"/>. Pure.</summary>
    /// <param name="manifest">The cluster manifest.</param>
    /// <param name="silo">The silo that would be called.</param>
    /// <param name="grainInterface">The grain interface type of the method's interface.</param>
    /// <param name="method">The method, as THIS build declares it.</param>
    /// <returns><c>true</c> only when that silo's own manifest names the method.</returns>
    public static bool Has(
        ClusterManifest? manifest, SiloAddress silo, GrainInterfaceType grainInterface, MethodInfo method) =>
        manifest is not null
        && manifest.Silos.TryGetValue(silo, out var siloManifest)
        && siloManifest.Interfaces.TryGetValue(grainInterface, out var published)
        && published.Properties.TryGetValue(Key, out var methods)
        && methods.Split(Separator).Contains(SignatureOf(method), StringComparer.Ordinal);

    /// <summary>Name and parameter types, without assembly versions, so that two builds compare equal.</summary>
    /// <param name="method">The method.</param>
    /// <returns>The published form, for example <c>HostedAmong(System.String[])</c>.</returns>
    public static string SignatureOf(MethodInfo method) =>
        $"{method.Name}({string.Join(',', method.GetParameters().Select(p => p.ParameterType.ToString()))})";
}
