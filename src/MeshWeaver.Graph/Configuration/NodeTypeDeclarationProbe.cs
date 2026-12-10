using System.Text.Json;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;

namespace MeshWeaver.Graph.Configuration;

/// <summary>
/// The one implementation of <see cref="INodeTypeDeclarationProbe"/> — the layer that owns
/// <see cref="NodeTypeDefinition"/> answering the question the write boundaries in
/// <c>MeshWeaver.Mesh.Contract</c> cannot phrase (see that interface for the layering).
///
/// <para>🚨 <b>The test is deliberately one-sided</b>: it may only ever say "definitely not a
/// declaration", never "definitely is one". A false positive refuses a write that would have
/// worked, so every uncertain shape falls through — which is why BOTH of these must hold:</para>
/// <list type="bullet">
///   <item>the node DECLARES a NodeType that is not <see cref="MeshNode.NodeTypePath"/> — a
///     null/empty <c>NodeType</c> proves nothing (several built-in declarations, e.g. Role and
///     Group, leave it unset), and one that says <c>NodeType</c> is a declaration by
///     construction;</item>
///   <item>and its content does not convert to a <see cref="NodeTypeDefinition"/>. Untyped JSON
///     deserialises into one happily, so this branch is only reached by content typed as something
///     else entirely — <c>PluginContent</c> in the incident.</item>
/// </list>
///
/// <para>🚨 <b>No logger reaches <c>ContentAs</c> here, on purpose.</b> A non-convertible
/// candidate is this method's NORMAL INPUT — it is what the probe exists to find — so reporting
/// it as a conversion fault publishes a bare, subject-free
/// <c>As&lt;NodeTypeDefinition&gt; for Feedback: value is PluginContent</c> line at <c>Error</c>
/// that names neither the instance nor the reason. That line WAS the only evidence
/// Systemorph/MeshWeaver#2231 ever had, and it is what this replaces: the caller reports the
/// collision once, with both sides named.</para>
/// </summary>
/// <param name="hub">The hub asking. Its <see cref="IMessageHub.JsonSerializerOptions"/> carry the
/// TypeRegistry that resolves a stored <c>$type</c>, which is why this is scoped to a hub rather
/// than shared: a probe holding another hub's registry answers about another hub's world.</param>
internal sealed class NodeTypeDeclarationProbe(IMessageHub hub) : INodeTypeDeclarationProbe
{
    /// <inheritdoc />
    public string? DescribeNonDeclaration(MeshNode candidate) =>
        IsProvablyNotADeclaration(candidate, hub.JsonSerializerOptions)
            ? Describe(candidate)
            : null;

    /// <summary>
    /// The one wording for "what is sitting on this path". Every seam that reports the collision
    /// says it this way — the write boundaries through
    /// <see cref="DescribeNonDeclaration"/>, the activation probe through
    /// <c>NodeTypeEnrichmentHelpers.ProbeCollision</c>, and the slow path's terminal branch — so
    /// an operator who has met one has read them all. Three copies of this sentence is how the
    /// boundaries start describing one fact differently, which is the smaller sibling of the
    /// defect this whole class exists to close.
    /// </summary>
    /// <param name="occupant">The node on the NodeType's path.</param>
    /// <returns>The occupant phrase, e.g. <c>'Feedback' is a 'Store/Plugin' node</c>.</returns>
    internal static string Describe(MeshNode occupant) =>
        $"'{occupant.Path}' is a '{occupant.NodeType}' node";

    /// <summary>
    /// The predicate itself, static so the activation boundary
    /// (<c>NodeTypeEnrichmentHelpers.ProbeCollision</c>) applies the SAME one rather than a second
    /// copy — two copies of this predicate is how a write that accepts and an activation that
    /// refuses drift apart, which is the defect being fixed.
    /// </summary>
    /// <param name="candidate">The node occupying the NodeType's path.</param>
    /// <param name="options">The hub's serializer options.</param>
    /// <returns>True only when the candidate is PROVABLY not a NodeType declaration.</returns>
    internal static bool IsProvablyNotADeclaration(
        MeshNode candidate, JsonSerializerOptions options) =>
        !string.IsNullOrEmpty(candidate.NodeType)
        && !string.Equals(candidate.NodeType, MeshNode.NodeTypePath, StringComparison.OrdinalIgnoreCase)
        && candidate.ContentAs<NodeTypeDefinition>(options) is null;

    /// <summary>
    /// A STATIC node that is an INSTANCE rather than a type registration — <c>Role/Editor</c>
    /// (a <c>Role</c> node), <c>Admin/UiContribution/About</c> (a <c>UiContribution</c> node).
    /// Static providers serve both shapes side by side, so "a static node is at this path" is not
    /// "a type is registered at this path" (Systemorph/MeshWeaver#8814).
    ///
    /// <para>The test is the activation boundary's own: <c>EnrichWithNodeType</c>'s static
    /// fast-path binds any provider node that carries a <see cref="MeshNode.HubConfiguration"/>,
    /// and everything else falls through to the collision probe, which convicts exactly what
    /// <see cref="IsProvablyNotADeclaration"/> convicts. A static node with no hub configuration
    /// that is provably not a declaration therefore can never be bound as a type, so nothing may
    /// offer it as one or accept it as one.</para>
    /// </summary>
    /// <param name="staticNode">A node served by an <c>IStaticNodeProvider</c>.</param>
    /// <param name="options">The hub's serializer options.</param>
    /// <returns>True when the static node can never serve as a NodeType.</returns>
    internal static bool IsStaticInstance(MeshNode staticNode, JsonSerializerOptions options) =>
        staticNode.HubConfiguration is null && IsProvablyNotADeclaration(staticNode, options);
}
