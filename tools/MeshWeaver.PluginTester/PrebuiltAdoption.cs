using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.IO.Compression;
using System.Reflection;
using MeshWeaver.Compiler;
using MeshWeaver.Plugin.Packaging;

// The capability the combo verifier reads off this assembly's metadata before it passes
// `compile --prebuilt` (MeshWeaver#8504): a gate host whose tester predates the option is asked to
// compile everything, exactly as before, instead of being handed an argument it would refuse.
[assembly: AssemblyMetadata(
    MeshWeaver.PluginTester.PrebuiltAdoption.CapabilityKey,
    MeshWeaver.PluginTester.PrebuiltAdoption.CapabilityValue)]

namespace MeshWeaver.PluginTester;

/// <summary>
/// 🚨 <b>The bake ADOPTS a sealed NodeType assembly instead of compiling it when that assembly was
/// compiled from exactly the inputs this tree holds</b> (<c>compile --prebuilt &lt;dir&gt;</c>,
/// MeshWeaver#8504). The combo verification of the largest instance compiled 320 NodeTypes
/// (1,079 s wall, 4,099 s of compile work) before its gate could start, and its 45-minute job was
/// killed before a verdict on most runs. Two thirds of those types were already sealed, for the same
/// framework identity, by their producing repositories — the combo only re-baked them because its
/// reuse was decided per PACKAGE by byte identity (a doc page or an <c>index.json</c> that differed
/// rebuilt the whole package) and because the packages a rebuilt one needs installed were compiled
/// again with it.
///
/// <para><b>When a sealed assembly stands for a NodeType.</b> All of these, or the type compiles and
/// the reason is counted:</para>
/// <list type="number">
///   <item>a fetched bundle carries an assembly for the type's path, keyed to THIS bake's framework
///     identity (the reference set);</item>
///   <item>its recorded <see cref="NodeTypeSourceFingerprint"/> — the producer's fingerprint of the
///     sources AND the <c>@@</c>-include closure — equals the fingerprint of the type's inputs in this
///     tree, the very comparison a mesh makes before it adopts a bundle
///     (<c>PrebuiltAssemblySeeder</c>, <c>AdoptedVerified</c>);</item>
///   <item>the type's own DEFINITION file (its <c>configuration</c> lambda, content collections and
///     source queries, which the fingerprint does not cover) is byte-for-byte the one the producer
///     sealed beside the assembly — stricter than a mesh's adoption, so the verdict can only be as
///     accurate as a compile, never less;</item>
///   <item>its dependency record validates against this bake's host
///     (<see cref="CompiledDependencies.Validate"/>, the record a mesh validates on adoption: the
///     composed modules and the toolchain);</item>
///   <item>the type declares no <c>#r "nuget:"</c> reference (its resolution is network state, the
///     same exclusion the compile cache makes).</item>
/// </list>
///
/// <para><b>What an adoption carries.</b> The sealed DLL/PDB, dependency record and dependency edges,
/// with the bundle entry, source snapshot and fingerprint written exactly as a compile writes them —
/// a consumer cannot tell an adopted entry from a compiled one, and must not. What it does NOT carry
/// is a warning measurement: the producer's gate judged those. A bake whose warning ratchets are
/// ENFORCED therefore refuses <c>--prebuilt</c> (an adopted type would read as "compiled clean" and
/// mark its baseline entries stale).</para>
/// </summary>
internal sealed class PrebuiltAdoption
{
    /// <summary>The <see cref="AssemblyMetadataAttribute"/> key a gate host's tester declares its
    /// capabilities under.</summary>
    public const string CapabilityKey = "MeshWeaver.PluginTester.Capabilities";

    /// <summary>The capability value: <c>compile</c> accepts <c>--prebuilt &lt;dir&gt;</c>.</summary>
    public const string CapabilityValue = "compile-prebuilt";

    /// <summary>Why a type was compiled rather than adopted — the counted reasons.</summary>
    public static class Reasons
    {
        /// <summary>No fetched bundle carries an assembly for the path.</summary>
        public const string NotSealed = "no sealed assembly";
        /// <summary>The bundle is keyed to another framework identity.</summary>
        public const string OtherIdentity = "another framework identity";
        /// <summary>The producer recorded no fingerprint, or the tree's sources differ.</summary>
        public const string SourceDiffers = "different sources";
        /// <summary>The definition file differs, or the seal carries none.</summary>
        public const string DefinitionDiffers = "different definition";
        /// <summary>The dependency record is absent or does not validate here.</summary>
        public const string DependencyRecord = "dependency record";
        /// <summary>The type declares NuGet references.</summary>
        public const string NuGet = "nuget references";
        /// <summary>The bundle could not be read.</summary>
        public const string Unreadable = "unreadable bundle";
    }

    private sealed record Offer(string Bundle, string? FrameworkMvid, BundleReader.AssemblyRef Assembly);

    private readonly ImmutableDictionary<string, ImmutableArray<Offer>> offers;
    private readonly ConcurrentDictionary<string, int> declined = new(StringComparer.Ordinal);
    private int adopted;

    private PrebuiltAdoption(ImmutableDictionary<string, ImmutableArray<Offer>> offers, int bundles)
    {
        this.offers = offers;
        Bundles = bundles;
    }

    /// <summary>How many bundles were indexed.</summary>
    public int Bundles { get; }

    /// <summary>How many NodeType assemblies the indexed bundles offer.</summary>
    public int Offered => offers.Values.Sum(o => o.Length);

    /// <summary>Types adopted so far.</summary>
    public int Adopted => Volatile.Read(ref adopted);

    /// <summary>Types compiled so far, by reason.</summary>
    public ImmutableSortedDictionary<string, int> Declined =>
        declined.ToImmutableSortedDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

    /// <summary>
    /// Indexes every <c>*.zip</c> in <paramref name="directories"/> by NodeType path, reading only the
    /// manifests. A directory that is absent or a bundle that cannot be read is named in
    /// <paramref name="problems"/> and offers nothing — every type it would have covered compiles.
    /// </summary>
    /// <param name="directories">The sealed-bundle directories, in the order given.</param>
    /// <param name="problems">What could not be read.</param>
    public static PrebuiltAdoption Open(IReadOnlyList<string> directories, out ImmutableArray<string> problems)
    {
        var index = new Dictionary<string, ImmutableArray<Offer>.Builder>(StringComparer.Ordinal);
        var found = ImmutableArray.CreateBuilder<string>();
        var bundles = 0;
        foreach (var directory in directories)
        {
            if (!Directory.Exists(directory))
            {
                found.Add($"prebuilt directory '{directory}' does not exist — it offers nothing");
                continue;
            }
            foreach (var file in Directory.EnumerateFiles(directory, "*.zip", SearchOption.TopDirectoryOnly)
                         .OrderBy(f => f, StringComparer.Ordinal))
            {
                BundleReader.Manifest? manifest;
                try
                {
                    manifest = BundleReader.ReadManifest(file);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException
                                               or System.Text.Json.JsonException or UnauthorizedAccessException)
                {
                    found.Add($"'{file}' is not a readable bundle ({ex.GetType().Name}: {ex.Message}) — it offers nothing");
                    continue;
                }
                if (manifest?.Assemblies is not { Count: > 0 } assemblies)
                    continue;
                bundles++;
                foreach (var assembly in assemblies)
                {
                    if (!index.TryGetValue(assembly.NodePath, out var list))
                        index[assembly.NodePath] = list = ImmutableArray.CreateBuilder<Offer>();
                    list.Add(new Offer(file, manifest.FrameworkMvid, assembly));
                }
            }
        }
        problems = found.ToImmutable();
        return new PrebuiltAdoption(
            index.ToImmutableDictionary(kv => kv.Key, kv => kv.Value.ToImmutable(), StringComparer.Ordinal),
            bundles);
    }

    /// <summary>
    /// The decision for one NodeType, without side effects: the offer that stands for it, or null and
    /// the reason it compiles.
    /// </summary>
    /// <param name="nodePath">The NodeType's path.</param>
    /// <param name="fingerprint">The fingerprint of the type's inputs in THIS tree
    /// (<see cref="NodeTypeSourceFingerprint.Compute(IEnumerable{MeshWeaver.Mesh.MeshNode}, string, IReadOnlyDictionary{string, string}, Microsoft.Extensions.Logging.ILogger?)"/>).</param>
    /// <param name="definitionFile">The bytes of the type's own definition file in this tree.</param>
    /// <param name="definitionContentPath">That file's path relative to its package folder — the
    /// path the producer's bundle content carries it under.</param>
    /// <param name="hasNuGetReferences">Whether the type declares <c>#r "nuget:"</c> references.</param>
    /// <param name="frameworkIdentity">This bake's framework identity.</param>
    /// <param name="idOf">This bake's dependency-id resolver.</param>
    /// <param name="toolchainId">This bake's toolchain id.</param>
    internal (string? Bundle, string Reason) Decide(
        string nodePath, string fingerprint, byte[] definitionFile, string definitionContentPath,
        bool hasNuGetReferences, string frameworkIdentity, Func<string, string?> idOf, string toolchainId)
    {
        if (!offers.TryGetValue(nodePath, out var candidates) || candidates.IsEmpty)
            return (null, Reasons.NotSealed);
        if (hasNuGetReferences)
            return (null, Reasons.NuGet);

        // The first offer every check accepts. Each check is about the INPUTS, so any offer that
        // passes all of them is this tree's build; the reason reported is the furthest one reached.
        var reason = Reasons.OtherIdentity;
        foreach (var offer in candidates)
        {
            if (!string.Equals(offer.FrameworkMvid, frameworkIdentity, StringComparison.Ordinal))
                continue;
            if (offer.Assembly.SourceFingerprint is not { Length: > 0 } sealedFingerprint
                || !string.Equals(sealedFingerprint, fingerprint, StringComparison.Ordinal))
            {
                reason = Furthest(reason, Reasons.SourceDiffers);
                continue;
            }
            byte[]? sealedDefinition;
            try
            {
                sealedDefinition = ReadContentFile(offer.Bundle, definitionContentPath);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                reason = Furthest(reason, Reasons.Unreadable);
                continue;
            }
            if (sealedDefinition is null || !sealedDefinition.AsSpan().SequenceEqual(definitionFile))
            {
                reason = Furthest(reason, Reasons.DefinitionDiffers);
                continue;
            }
            if (offer.Assembly.Dependencies is not { } record
                || !CompiledDependencies.Validate(record, idOf, toolchainId).IsSatisfied)
            {
                reason = Furthest(reason, Reasons.DependencyRecord);
                continue;
            }
            return (offer.Bundle, "");
        }
        return (null, reason);
    }

    /// <summary>
    /// Adopts the type when <see cref="Decide"/> accepts an offer: extracts its DLL/PDB into
    /// <paramref name="compileDirectory"/> and returns the compile result a successful compile of the
    /// same inputs would have returned. Null when the type must compile; the reason is counted.
    /// </summary>
    /// <param name="nodePath">The NodeType's path.</param>
    /// <param name="inputs">The type's resolved compile inputs in this tree.</param>
    /// <param name="fingerprint">The fingerprint of those inputs.</param>
    /// <param name="definitionFile">The bytes of the type's own definition file.</param>
    /// <param name="definitionContentPath">That file's package-relative path.</param>
    /// <param name="frameworkIdentity">This bake's framework identity.</param>
    /// <param name="idOf">This bake's dependency-id resolver.</param>
    /// <param name="toolchainId">This bake's toolchain id.</param>
    /// <param name="compileDirectory">Where the adopted bytes are written (the compile's own
    /// directory).</param>
    public NodeSetCompiler.CompiledNode? TryAdopt(
        string nodePath, NodeSetCompiler.CompileInputs inputs, string fingerprint,
        byte[] definitionFile, string definitionContentPath,
        string frameworkIdentity, Func<string, string?> idOf, string toolchainId, string compileDirectory)
    {
        var (bundle, reason) = Decide(nodePath, fingerprint, definitionFile, definitionContentPath,
            inputs.NuGetReferences.Length > 0, frameworkIdentity, idOf, toolchainId);
        if (bundle is null)
            return Decline(reason);

        BundleReader.Payload? payload;
        try
        {
            payload = BundleReader.ReadFile(bundle, ImmutableHashSet.Create(StringComparer.Ordinal, nodePath))
                .Assemblies.FirstOrDefault(p => string.Equals(p.NodePath, nodePath, StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return Decline(Reasons.Unreadable);
        }
        if (payload?.Dependencies is not { } dependencies)
            return Decline(Reasons.Unreadable);

        Directory.CreateDirectory(compileDirectory);
        var name = CodeConventions.SanitizeNodeName(nodePath);
        var dll = Path.Combine(compileDirectory, name + ".dll");
        File.WriteAllBytes(dll, payload.Assembly);
        string? pdb = null;
        if (payload.Pdb is { } symbols)
        {
            pdb = Path.Combine(compileDirectory, name + ".pdb");
            File.WriteAllBytes(pdb, symbols);
        }
        Interlocked.Increment(ref adopted);
        return new NodeSetCompiler.CompiledNode(
            nodePath, dll, pdb, inputs,
            dependencies.ToImmutableSortedDictionary(StringComparer.Ordinal))
        {
            DependencyEdges = payload.DependencyEdges is { } edges ? DependencyEdgesFile.FromBundleJson(edges) : null,
        };
    }

    /// <summary>Counts a type that compiles for a reason found outside <see cref="TryAdopt"/>.</summary>
    /// <param name="reason">One of <see cref="Reasons"/>.</param>
    public NodeSetCompiler.CompiledNode? Decline(string reason)
    {
        declined.AddOrUpdate(reason, 1, (_, n) => n + 1);
        return null;
    }

    /// <summary>The log line the bake prints once every type settled.</summary>
    public string Summary()
    {
        var declinedNow = Declined;
        var compiled = declinedNow.Values.Sum();
        return $"bake: prebuilt: {Adopted} of {Adopted + compiled} NodeType(s) adopted from {Bundles} sealed "
               + $"bundle(s) (identity, source fingerprint, definition and dependency record equal), "
               + $"{compiled} compiled"
               + (declinedNow.IsEmpty
                   ? ""
                   : " — " + string.Join(", ", declinedNow.Select(kv => $"{kv.Value} {kv.Key}")));
    }

    private static readonly ImmutableArray<string> Order =
    [
        Reasons.OtherIdentity, Reasons.SourceDiffers, Reasons.Unreadable, Reasons.DefinitionDiffers,
        Reasons.DependencyRecord,
    ];

    private static string Furthest(string current, string next) =>
        Order.IndexOf(next) > Order.IndexOf(current) ? next : current;

    private static byte[]? ReadContentFile(string bundle, string relativePath)
    {
        using var archive = ZipFile.OpenRead(bundle);
        var entry = archive.GetEntry($"{NuGetPackageWriter.ContentFolder}/{relativePath}");
        if (entry is null)
            return null;
        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
