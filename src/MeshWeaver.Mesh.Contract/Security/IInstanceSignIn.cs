namespace MeshWeaver.Mesh.Security;

/// <summary>
/// Signs THIS installation in to another instance as itself: its registration key there is exchanged
/// for a short-lived token of the service identity that instance linked to it
/// (<see cref="ServiceIdentity.InstancePath"/>). No person's token is involved.
/// See <c>Doc/Architecture/InstanceIdentity</c>.
/// </summary>
public interface IInstanceSignIn
{
    /// <summary>
    /// A token for <paramref name="instanceUrl"/>, reused until shortly before it expires. COLD; emits
    /// once, or fails with a reason a person can act on: this installation is not registered there, the
    /// registration is not linked to an identity, or the instance cannot be reached. It never falls back
    /// to the registration key or to anonymous access.
    /// </summary>
    /// <param name="instanceUrl">The base URL of the other instance.</param>
    /// <param name="scopes">Scopes to limit the token to (<see cref="ApiTokenScope"/>); null for none.</param>
    /// <returns>The token.</returns>
    IObservable<string> Token(string instanceUrl, IReadOnlyCollection<string>? scopes = null);
}
