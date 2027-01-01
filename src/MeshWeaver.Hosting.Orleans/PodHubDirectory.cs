using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Reflection;
using MeshWeaver.Connection.Orleans;
using Microsoft.Extensions.DependencyInjection;
using Orleans.GrainDirectory;
using Orleans.Runtime;

namespace MeshWeaver.Hosting.Orleans;

/// <summary>
/// <see cref="IPodHubDirectory"/> on the directory this silo runs.
///
/// <para>A configured <see cref="IGrainDirectory"/> is public and is asked directly. Orleans' built-in one
/// (<c>LocalGrainDirectory</c>, what production runs) is internal and has no public lookup without the
/// cache, hence the reflection. When an Orleans update renames it, the lookup fails with a message that
/// says so, no claim is renewed, and <c>AHandOverLostInARollIsRepairedByTheOwnerTest</c> goes red.</para>
/// </summary>
/// <param name="services">The silo's services.</param>
internal sealed class PodHubDirectory(IServiceProvider services) : IPodHubDirectory
{
    private const string BuiltIn = "Orleans.Runtime.GrainDirectory.LocalGrainDirectory, Orleans.Runtime";

    /// <inheritdoc />
    public IObservable<SiloAddress?> HolderOf(GrainId grain) => Observable.Defer(() =>
        services.GetKeyedService<IGrainDirectory>("default") is { } configured
            ? configured.Lookup(grain).ToObservable().Select(entry => entry?.SiloAddress)
            : LookupBuiltIn(grain));

    private IObservable<SiloAddress?> LookupBuiltIn(GrainId grain)
    {
        var members = Members.Value;
        var asked = members.Lookup.Invoke(services.GetRequiredService(members.Directory), [grain, 0]) as Task
                    ?? throw new InvalidOperationException($"{BuiltIn}: LookupAsync returned no Task.");
        return asked.ToObservable().Select(_ => members.AddressOf(asked)?.SiloAddress);
    }

    /// <summary>
    /// Resolved once per process, because it cannot change within one. A failure is kept too: every later
    /// read throws the same exception, and the caller then leaves the claim as it is and logs a warning.
    /// </summary>
    private static readonly Lazy<BuiltInMembers> Members = new(Resolve);

    private sealed record BuiltInMembers(Type Directory, MethodInfo Lookup, Func<Task, GrainAddress?> AddressOf);

    private static BuiltInMembers Resolve()
    {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var directory = Type.GetType(BuiltIn)
                        ?? throw new InvalidOperationException($"Orleans no longer has {BuiltIn}.");
        var lookup = directory.GetMethod("LookupAsync", [typeof(GrainId), typeof(int)])
                     ?? throw new MissingMethodException(directory.FullName, "LookupAsync(GrainId, int)");
        var result = lookup.ReturnType.GetProperty("Result")
                     ?? throw new InvalidOperationException($"{BuiltIn}: LookupAsync no longer returns a value.");
        if (result.PropertyType.GetProperty("Address", any) is { } property)
            return new(directory, lookup, answered => (GrainAddress?)property.GetValue(result.GetValue(answered)));
        return result.PropertyType.GetField("Address", any) is { } field
            ? new(directory, lookup, answered => (GrainAddress?)field.GetValue(result.GetValue(answered)))
            : throw new InvalidOperationException($"{BuiltIn}: {result.PropertyType} no longer has an Address.");
    }
}
