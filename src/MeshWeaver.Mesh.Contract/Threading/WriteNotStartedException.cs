namespace MeshWeaver.Mesh.Threading;

/// <summary>
/// A queued write was refused before it started, so the store never saw it. It is a cancellation for every
/// caller that treats it as one, but unlike a cancelled EXECUTING write its outcome is known: nothing was
/// written (MeshWeaver#9684).
/// </summary>
/// <param name="message">Which lane refused the write, and why.</param>
public sealed class WriteNotStartedException(string message) : OperationCanceledException(message);
