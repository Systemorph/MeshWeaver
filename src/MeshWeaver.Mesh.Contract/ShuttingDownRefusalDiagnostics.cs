using MeshWeaver.Messaging;

namespace MeshWeaver.Mesh;

/// <summary>
/// What a <c>ShuttingDown</c> re-ask of <c>MeshNodeStreamHandle.UpdateRemote</c> says about itself in its
/// Warning: WHICH activation refused the patch, and WHICH local instance the teardown join
/// (<c>LocalTeardownJoin</c>, #7326) would have waited for.
///
/// <para>Diagnostics only. The two re-enqueue Warnings used to name neither, and the join's own
/// "holding the re-ask" line is Debug, so a write refused three times within milliseconds could not be told apart from
/// one whose join had nothing to wait for (no local instance: the owner is on another silo or already gone) or
/// whose join settled while routing still handed the re-ask to a disposing activation
/// (Systemorph/MeshWeaver#8867). No decision reads this text.</para>
/// </summary>
internal static class ShuttingDownRefusalDiagnostics
{
    /// <summary>The sentence a re-enqueue Warning appends.</summary>
    /// <param name="refusalText">The refusal's message; it carries the refusing activation's tag
    /// (<c>ShutdownNack.ExtractActivationTag</c>) or none.</param>
    /// <param name="localInstance">What <c>LocalTeardownJoin.LocalInstanceOf</c> finds for the address from the
    /// writing hub, or <c>null</c> when no local instance serves it.</param>
    internal static string Describe(string? refusalText, IMessageHub? localInstance)
    {
        var refusedBy = ShutdownNack.ExtractActivationTag(refusalText);
        var refuser = refusedBy is null
            ? "refusing activation: the refusal carries no activation tag"
            : $"refusing activation: #{refusedBy}";
        const string LocalLabel = "local instance of the address on the writing hub's host chain";
        if (localInstance is null)
            return $"{refuser}; {LocalLabel}: none (the teardown join answers at once)";

        var token = ShutdownNack.ActivationToken(localInstance);
        var relation = refusedBy is null
            ? "refuser unknown"
            : string.Equals(refusedBy, token, System.StringComparison.OrdinalIgnoreCase)
                ? "it IS the refuser"
                : "it is NOT the refuser";
        var join = localInstance.IsDisposing
            ? "disposing: the teardown join waits for its disposal"
            : "not disposing: the teardown join answers at once";
        return $"{refuser}; {LocalLabel}: RunLevel={localInstance.RunLevel}, activation #{token} ({relation}; {join})";
    }
}
