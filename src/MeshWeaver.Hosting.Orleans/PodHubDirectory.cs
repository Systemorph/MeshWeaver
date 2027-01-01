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
        var type = Type.GetType(BuiltIn)
                   ?? throw new InvalidOperationException($"Orleans no longer has {BuiltIn}.");
        var lookup = type.GetMethod("LookupAsync", [typeof(GrainId), typeof(int)])
                     ?? throw new MissingMethodException(type.FullName, "LookupAsync(GrainId, int)");
        var asked = lookup.Invoke(services.GetRequiredService(type), [grain, 0]) as Task
                    ?? throw new InvalidOperationException($"{BuiltIn}: LookupAsync no longer returns a Task.");
        return asked.ToObservable().Select(_ => AddressOf(asked)?.SiloAddress);
    }

    private static GrainAddress? AddressOf(Task answered)
    {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var answer = answered.GetType().GetProperty("Result")?.GetValue(answered)
                     ?? throw new InvalidOperationException($"{BuiltIn}: LookupAsync no longer returns a value.");
        var type = answer.GetType();
        if (type.GetProperty("Address", any) is { } property)
            return (GrainAddress?)property.GetValue(answer);
        return type.GetField("Address", any) is { } field
            ? (GrainAddress?)field.GetValue(answer)
            : throw new InvalidOperationException($"{BuiltIn}: {type} no longer has an Address.");
    }
}
