using System.Collections.Immutable;
using System.Reflection;
using MeshWeaver.Mesh.Security;

namespace MeshWeaver.Mesh.Services;

/// <summary>
/// Declares an <see cref="INodeValidator"/> in a NodeType's own <c>Source/</c> as a validator FOR THAT
/// NodeType: it takes part in the create of every node whose <see cref="MeshNode.NodeType"/> is the
/// NodeType the source was compiled for (MeshWeaver#9803).
///
/// <para><b>Why it exists.</b> A node-native package — a NodeType defined as data, its C# compiled live by
/// the mesh, with no <c>content.module</c> — has no DI container of its own to register a validator in: the
/// create chain resolves <see cref="INodeValidator"/>s from the hub that EXECUTES the create (a session or
/// portal hub), and the new node's own hub does not exist yet. So such a package could not refuse a create
/// with a domain rule at all; a write that ignored the rule was simply stored.</para>
///
/// <para><b>How it is wired.</b> When this process loads a build of the NodeType — its compile, a cache hit,
/// or the hydration of a stored build — the compiler records the attributed validator types against the
/// NodeType path in <see cref="NodeTypeValidatorRegistry"/>. The create chain appends them after the
/// registered (DI) validators, constructs each one against the executing hub's services exactly as a scoped
/// DI validator is constructed (its constructor may take <c>IMessageHub</c>, a logger, …), and holds it to
/// the same one-verdict contract.</para>
///
/// <para>🚨 <b>What it does not cover.</b> A NodeType whose build this process has not loaded yet has no
/// entry, and its declared validators do not run for that create (the registry logs it). Loading a build
/// on the create path would compile or hydrate inside every create, including the instance creates of a
/// package import whose sources may not all be imported yet. Update and delete are not wired either: only
/// <see cref="NodeOperation.Create"/> consults the registry.</para>
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class NodeTypeValidatorAttribute : Attribute;

/// <summary>
/// The process-wide map from a compiled NodeType's path to the <see cref="NodeTypeValidatorAttribute"/>
/// validators its newest loaded build declares (MeshWeaver#9803). Written by the NodeType compiler when it
/// scans a loaded build, read by the create chain. Instance state only (a mesh singleton); no static state.
/// </summary>
public sealed class NodeTypeValidatorRegistry
{
    private ImmutableDictionary<string, ImmutableArray<Type>> byNodeType =
        ImmutableDictionary.Create<string, ImmutableArray<Type>>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Records the validators a loaded build of <paramref name="nodeType"/> declares.
    /// </summary>
    /// <param name="nodeType">The NodeType path the build was compiled for.</param>
    /// <param name="validators">The declared validator types (may be empty — a build declaring none clears an
    /// older build's entry when it is the published one).</param>
    /// <param name="publishesTheBuild">True when this build is the newly published generation; it then
    /// replaces whatever is recorded. False for a READ of stored bytes (a hydration, which may be an older
    /// pinned release): it records only when nothing is recorded yet, so a reader never moves the entry back
    /// to an older build.</param>
    public void Record(string nodeType, IEnumerable<Type> validators, bool publishesTheBuild)
    {
        if (string.IsNullOrEmpty(nodeType))
            return;
        var declared = validators.Distinct().ToImmutableArray();
        if (publishesTheBuild)
            ImmutableInterlocked.AddOrUpdate(ref byNodeType, nodeType, declared, (_, _) => declared);
        else
            ImmutableInterlocked.GetOrAdd(ref byNodeType, nodeType, declared);
    }

    /// <summary>
    /// Whether a loaded build of <paramref name="nodeType"/> has been recorded, and the validators it
    /// declares (empty when it declares none).
    /// </summary>
    /// <param name="nodeType">The NodeType path of the node being created.</param>
    /// <param name="validators">The declared validator types, or empty.</param>
    /// <returns>True when this process has loaded a build of the NodeType.</returns>
    public bool TryGet(string? nodeType, out ImmutableArray<Type> validators)
    {
        if (!string.IsNullOrEmpty(nodeType) && byNodeType.TryGetValue(nodeType, out validators))
            return true;
        validators = [];
        return false;
    }

    /// <summary>
    /// The <see cref="NodeTypeValidatorAttribute"/> validators an assembly declares: concrete classes that
    /// implement <see cref="INodeValidator"/> and carry the attribute. Pure over the given types.
    /// </summary>
    /// <param name="types">The assembly's types.</param>
    /// <returns>The declared validator types, ordered by full name (ordinal) — the order they join the
    /// create chain in, so it must not depend on reflection's enumeration order.</returns>
    public static ImmutableArray<Type> Discover(IEnumerable<Type> types) =>
        types
            .Where(t => t is { IsClass: true, IsAbstract: false }
                        && typeof(INodeValidator).IsAssignableFrom(t)
                        && t.GetCustomAttribute<NodeTypeValidatorAttribute>(inherit: false) is not null)
            .OrderBy(t => t.FullName ?? t.Name, StringComparer.Ordinal)
            .ToImmutableArray();
}
