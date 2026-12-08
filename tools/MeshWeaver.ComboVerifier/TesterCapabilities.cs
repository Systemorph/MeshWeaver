using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace MeshWeaver.ComboVerifier;

/// <summary>
/// What the gate host's tester CLI declares it can do — read off its assembly METADATA, never by
/// starting it (MeshWeaver#8504). The combo verifier is built from the newest core commit, while the
/// gate host's tester comes from the instance's roll target, which may be an older release set: an
/// argument that tester does not know would kill the bake (exit 2) and land a NotVerifiable about
/// the candidate. So an option newer than the oldest tester in the fleet is passed only when the
/// tester declares it, and a tester that declares nothing is run exactly as before.
///
/// <para>The declaration is an <c>[assembly: AssemblyMetadata("MeshWeaver.PluginTester.Capabilities",
/// "&lt;capability&gt;")]</c> attribute (<c>PrebuiltAdoption.CapabilityKey</c> in the tester). It is
/// read with <see cref="MetadataReader"/>, so no foreign assembly is loaded into this process.</para>
/// </summary>
public static class TesterCapabilities
{
    /// <summary>The metadata key (the tester's <c>PrebuiltAdoption.CapabilityKey</c>).</summary>
    public const string Key = "MeshWeaver.PluginTester.Capabilities";

    /// <summary><c>compile</c> accepts <c>--prebuilt &lt;dir&gt;</c> (the tester's
    /// <c>PrebuiltAdoption.CapabilityValue</c>).</summary>
    public const string CompilePrebuilt = "compile-prebuilt";

    /// <summary><c>compile</c> accepts <c>--compile-cache &lt;dir&gt;</c>, the cross-run compile
    /// cache (Doc/Architecture/NodeTypeCompileCache; the tester's <c>CompileCache.CapabilityValue</c>).
    /// A tester that declares only <see cref="CompilePrebuilt"/> accepts it too: the option shipped on
    /// 2026-11-15, three weeks before <c>--prebuilt</c> (2026-12-06), so every tester that declares
    /// anything has it — see <see cref="AcceptsCompileCache"/>.</summary>
    public const string CompileCache = "compile-cache";

    /// <summary>Whether a tester declaring <paramref name="declared"/> accepts
    /// <c>compile --compile-cache</c>: it declares <see cref="CompileCache"/>, or it declares
    /// <see cref="CompilePrebuilt"/>, which is younger than the cache option. A tester that declares
    /// neither may predate both and is not handed the option.</summary>
    /// <param name="declared">What the tester declares (<see cref="Read"/>).</param>
    public static bool AcceptsCompileCache(ImmutableHashSet<string> declared) =>
        declared.Contains(CompileCache) || declared.Contains(CompilePrebuilt);

    /// <summary>Every capability the assembly at <paramref name="assemblyPath"/> declares; empty when
    /// the file is absent, unreadable or declares none — "unknown" is answered as "not supported".</summary>
    /// <param name="assemblyPath">The tester's <c>mw-plugin-test.dll</c>.</param>
    public static ImmutableHashSet<string> Read(string assemblyPath)
    {
        if (!File.Exists(assemblyPath))
            return [];
        try
        {
            using var stream = File.OpenRead(assemblyPath);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata)
                return [];
            var reader = pe.GetMetadataReader();
            var found = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
            foreach (var handle in reader.GetAssemblyDefinition().GetCustomAttributes())
            {
                var attribute = reader.GetCustomAttribute(handle);
                if (!IsAssemblyMetadata(reader, attribute))
                    continue;
                var blob = reader.GetBlobReader(attribute.Value);
                // Prolog 0x0001, then the two SerStrings of AssemblyMetadataAttribute(string, string).
                if (blob.Length < 2 || blob.ReadUInt16() != 1)
                    continue;
                var key = blob.ReadSerializedString();
                var value = blob.ReadSerializedString();
                if (string.Equals(key, Key, StringComparison.Ordinal) && value is { Length: > 0 })
                    found.Add(value);
            }
            return found.ToImmutable();
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool IsAssemblyMetadata(MetadataReader reader, CustomAttribute attribute)
    {
        if (attribute.Constructor.Kind != HandleKind.MemberReference)
            return false;
        var parent = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent;
        if (parent.Kind != HandleKind.TypeReference)
            return false;
        var type = reader.GetTypeReference((TypeReferenceHandle)parent);
        return reader.StringComparer.Equals(type.Name, "AssemblyMetadataAttribute")
               && reader.StringComparer.Equals(type.Namespace, "System.Reflection");
    }
}
