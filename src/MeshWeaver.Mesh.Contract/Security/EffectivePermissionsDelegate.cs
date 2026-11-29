using System.Reactive.Linq;
using MeshWeaver.Messaging;

namespace MeshWeaver.Mesh.Security;

/// <summary>
/// Delegate that produces the effective <see cref="Permission"/> set for
/// <paramref name="userId"/> on <paramref name="nodePath"/>. Injected into a
/// hub's <see cref="MessageHubConfiguration"/> via
/// <see cref="MessageHubPermissionExtensions.WithPermissionEvaluator"/>;
/// <c>HubPermissionExtensions</c> reads it back at every permission check.
/// When no delegate is configured, the default returns
/// <see cref="Permission.All"/> (no gating). <c>AddRowLevelSecurity()</c>
/// configures the real <see cref="PermissionEvaluator.GetEffectivePermissions(MeshWeaver.Messaging.IMessageHub, string, string)"/>
/// on the default node hub.
///
/// <para>Choosing the implementation at <em>configuration</em> time — not at
/// each call site — keeps the calling code symmetric across RLS-on /
/// RLS-off hubs. Application code always calls <c>hub.GetEffectivePermissions</c>;
/// the lambda the hub was configured with decides what actually happens.</para>
/// </summary>
public delegate IObservable<Permission> EffectivePermissionsDelegate(
    IMessageHub hub, string nodePath, string userId);

/// <summary>
/// Delegate that answers, live, whether <paramref name="userId"/> holds ANY of the roles
/// <paramref name="roleIds"/> at <paramref name="nodePath"/> (one fold for the set). Configured alongside
/// <see cref="EffectivePermissionsDelegate"/> by
/// <see cref="MessageHubPermissionExtensions.AddRowLevelSecurity"/> — the RLS implementation is
/// <see cref="PermissionEvaluator.HoldsAnyRole"/>, which reads the SAME role fold the permissions come
/// from. Without RLS the default answers <c>true</c> (no gating), symmetric with
/// <see cref="MessageHubPermissionExtensions.DefaultEvaluator"/>.
/// </summary>
public delegate IObservable<bool> HeldRoleDelegate(
    IMessageHub hub, string nodePath, string userId, IReadOnlyCollection<string> roleIds);

/// <summary>
/// <see cref="MessageHubConfiguration"/> extension for injecting an
/// <see cref="EffectivePermissionsDelegate"/>. Same shape as
/// <c>config.WithType&lt;T&gt;()</c> / <c>config.WithRequestTimeout(...)</c>
/// — fluent, hub-scoped, read via <c>hub.Configuration.Get&lt;T&gt;()</c>.
/// </summary>
public static class MessageHubPermissionExtensions
{
    /// <summary>
    /// Enables row-level security on this hub. Permission checks
    /// (<c>hub.CheckPermission</c> / <c>hub.GetEffectivePermissions</c>)
    /// evaluate against AccessAssignment nodes via
    /// <see cref="PermissionEvaluator"/>; without this call, every check
    /// returns <see cref="Permission.All"/>.
    /// </summary>
    public static MessageHubConfiguration AddRowLevelSecurity(this MessageHubConfiguration config)
        => config.WithPermissionEvaluator(PermissionEvaluator.GetEffectivePermissions)
            .WithHeldRoleEvaluator(PermissionEvaluator.HoldsAnyRole);

    /// <summary>
    /// Inject a custom <see cref="HeldRoleDelegate"/> (tests / non-standard evaluators).
    /// </summary>
    public static MessageHubConfiguration WithHeldRoleEvaluator(
        this MessageHubConfiguration config,
        HeldRoleDelegate evaluator)
    {
        ArgumentNullException.ThrowIfNull(evaluator);
        return config.Set(evaluator);
    }

    /// <summary>Default held-role evaluator: no RLS, every role held everywhere.</summary>
    public static readonly HeldRoleDelegate DefaultHeldRoleEvaluator =
        (_, _, _, _) => Observable.Return(true);

    /// <summary>
    /// Lower-level overload: inject a custom <see cref="EffectivePermissionsDelegate"/>
    /// (for tests / non-standard evaluators).
    /// </summary>
    public static MessageHubConfiguration WithPermissionEvaluator(
        this MessageHubConfiguration config,
        EffectivePermissionsDelegate evaluator)
    {
        ArgumentNullException.ThrowIfNull(evaluator);
        return config.Set(evaluator);
    }

    /// <summary>Default evaluator: no RLS, full access everywhere.</summary>
    public static readonly EffectivePermissionsDelegate DefaultEvaluator =
        (_, _, _) => Observable.Return(Permission.All);
}
