using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;

namespace MeshWeaver.Mesh;

/// <summary>
/// Configuration for a node type that defines how to handle nodes of a specific type.
/// Maps a NodeType string (e.g., "org", "project", "story") to:
/// - DataType: The CLR type for Content serialization/deserialization
/// - HubConfiguration: The factory for configuring the message hub
/// </summary>
public record NodeTypeConfiguration
{
    /// <summary>
    /// The node type identifier (e.g., "org", "project", "story", "pricing").
    /// This matches MeshNode.NodeType.
    /// </summary>
    public required string NodeType { get; init; }

    /// <summary>
    /// The CLR type of the content entity for this node type.
    /// Used for serialization/deserialization of MeshNode.Content.
    /// </summary>
    public required Type DataType { get; init; }

    /// <summary>
    /// Factory function to configure the message hub for this node type.
    /// </summary>
    public required Func<MessageHubConfiguration, MessageHubConfiguration> HubConfiguration { get; init; }

    /// <summary>
    /// Optional display name for the node type.
    /// </summary>
    public string? DisplayName { get; init; }

    /// <summary>
    /// Optional icon URL or identifier for UI display.
    /// </summary>
    public string? Icon { get; init; }

    /// <summary>
    /// Optional description for the node type.
    /// </summary>
    public string? Description { get; init; }

    /// <summary>
    /// The message every retired validator member carries. Kept in one place so the property and both
    /// <c>WithValidator</c> overloads say the same thing.
    /// </summary>
    internal const string ValidatorTypesRetired =
        "Never read: no create/update/delete pipeline consults NodeTypeConfiguration.ValidatorTypes, so a "
        + "validator added here does not run (MeshWeaver#8932). Register the validator in DI instead "
        + "(services.AddSingleton<INodeValidator, TValidator>()) and match the node's NodeType inside Validate.";

    /// <summary>
    /// RETIRED — nothing reads it. Validators run from DI (<c>GetServices&lt;INodeValidator&gt;()</c>) on every
    /// node-operation route; no route consults this list, so a type listed here was silently ignored
    /// (MeshWeaver#8932). Kept, and still recorded, only so code compiled against it keeps compiling:
    /// <see cref="NodeTypeConfiguration"/> is reachable from runtime-compiled cells, and a public symbol
    /// such a cell may call is retired as a warning, never deleted.
    /// </summary>
    [Obsolete(ValidatorTypesRetired, error: false)]
    public IReadOnlyCollection<Type> ValidatorTypes { get; init; } = [];

    /// <summary>
    /// RETIRED — the validator is recorded on <see cref="ValidatorTypes"/>, which nothing reads, so it never
    /// runs. Register an <see cref="INodeValidator"/> in DI instead.
    /// </summary>
    [Obsolete(ValidatorTypesRetired, error: false)]
    public NodeTypeConfiguration WithValidator<T>() where T : INodeValidator
        => this with { ValidatorTypes = [.. ValidatorTypes, typeof(T)] };

    /// <summary>
    /// RETIRED — the validator is recorded on <see cref="ValidatorTypes"/>, which nothing reads, so it never
    /// runs. Register an <see cref="INodeValidator"/> in DI instead.
    /// </summary>
    [Obsolete(ValidatorTypesRetired, error: false)]
    public NodeTypeConfiguration WithValidator(Type validatorType)
    {
        if (!typeof(INodeValidator).IsAssignableFrom(validatorType))
            throw new ArgumentException($"Type {validatorType.Name} must implement INodeValidator", nameof(validatorType));
        return this with { ValidatorTypes = [.. ValidatorTypes, validatorType] };
    }
}
