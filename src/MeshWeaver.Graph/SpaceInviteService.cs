using System.Reactive.Linq;
using MeshWeaver.Data;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Graph;

/// <summary>The result of an <see cref="SpaceInviteService.Invite(string, string, string, bool, string?)"/> call.</summary>
public enum SpaceInviteOutcome
{
    /// <summary>The email already had an account — access was granted immediately.</summary>
    Granted,
    /// <summary>The email is not on the system yet — an invitation was created and a scheduled
    /// action will grant access (and pin) the moment their account is created.</summary>
    Invited,
}

/// <summary>
/// Invites a person (by email) to a Space. Two cases, composed from existing pieces — nothing new
/// invented:
/// <list type="bullet">
///   <item><b>Already on the system</b> → grant the role now (an AccessAssignment) and
///     optionally pin the Space to their dashboard.</item>
///   <item><b>Not yet on the system</b> → create an <c>Invitation</c> (the existing
///     <c>InvitationEmailSender</c> emails any Pending invitation; in invitation-only mode it also
///     unlocks onboarding) AND an <see cref="EventSubscription"/> that grants + pins the moment a
///     <c>User</c> with that email is created. So the access lands automatically on sign-up — surviving
///     restarts via <see cref="EventSubscriptionRunner"/>.</item>
/// </list>
/// The immediate grant runs under the CALLER's identity (the inviting admin, who has rights on the
/// Space). The lookup that decides which case applies runs as System (<see cref="AccountLookup"/>),
/// as does the dashboard pin on the invitee's own node; the Admin-partition writes (invitation + event
/// subscription) run as system too.
/// </summary>
public sealed class SpaceInviteService(
    IMessageHub hub,
    IMeshService meshService,
    AccessService accessService,
    ILogger<SpaceInviteService>? logger = null)
{
    /// <summary>Invites <paramref name="email"/> to <paramref name="spacePath"/> with <paramref name="role"/>
    /// (the Space flavour — also pins the Space to the dashboard when <paramref name="pin"/>).</summary>
    public IObservable<SpaceInviteOutcome> Invite(
        string spacePath, string email, string role, bool pin, string? invitedBy)
        => Invite(spacePath, email, role, pin, invitedBy, message: null);

    /// <summary>Invites <paramref name="email"/> to <paramref name="spacePath"/> with <paramref name="role"/>,
    /// carrying the host's personal <paramref name="message"/> into the invitation email
    /// (<see cref="Invitation.Message"/>). An existing account is granted immediately and is sent no
    /// invitation email, so the message travels only with an invitation.</summary>
    /// <remarks>An overload, not an optional parameter on the method above: an added optional
    /// parameter replaces the signature, and callers compiled against the old one — in-mesh code
    /// included — would no longer bind.</remarks>
    public IObservable<SpaceInviteOutcome> Invite(
        string spacePath, string email, string role, bool pin, string? invitedBy, string? message)
        => Invite(spacePath, email, role, pin, invitedBy, message, locale: null);

    /// <summary>Invites <paramref name="email"/> to <paramref name="spacePath"/> with <paramref name="role"/>,
    /// carrying the host's personal <paramref name="message"/> and the language the invitation email is
    /// written in (<see cref="Invitation.Locale"/>, #7482). The invitee has no account yet, so the host
    /// picks the language; <c>null</c> or blank <paramref name="locale"/> means the host's OWN language,
    /// read off their <see cref="AccessContext.Locale"/> when this is called.</summary>
    /// <remarks>An overload for the same reason as the one above.</remarks>
    public IObservable<SpaceInviteOutcome> Invite(
        string spacePath, string email, string role, bool pin, string? invitedBy, string? message, string? locale)
        => GrantOrScheduleAccess(spacePath, email, role, pin, invitedBy,
            note: $"Invited to space {spacePath}", message: message, locale: locale);

    /// <summary>
    /// The general grant-or-schedule primitive behind BOTH the Space invite and the granular Access
    /// Control "grant by email" path. Grants <paramref name="role"/> at <c>{nodePath}/_Access</c> to an
    /// existing account NOW; or — when no account exists yet — creates an <c>Invitation</c> plus a durable
    /// deferred <see cref="EventSubscription"/> (<see cref="EventContinuationType.GrantSpaceAccess"/> with
    /// <see cref="EventSubscription.TargetPath"/> = <paramref name="nodePath"/>,
    /// <see cref="EventSubscription.Role"/> = <paramref name="role"/>) that lands the SAME role at the SAME
    /// node path the moment a <c>User</c> with that email is created. The scheduled grant is byte-identical
    /// to the immediate one, so an invitee ends up with exactly the assignment an already-provisioned
    /// subject would. Space invites pass <paramref name="pin"/> = true (also pin the Space); the Access
    /// Control UI passes <paramref name="pin"/> = false (a bare granular grant — pinning is Space-only).
    /// </summary>
    public IObservable<SpaceInviteOutcome> GrantOrScheduleAccess(
        string nodePath, string email, string role, bool pin, string? invitedBy, string? note = null)
        => GrantOrScheduleAccess(nodePath, email, role, pin, invitedBy, note, message: null);

    /// <summary>
    /// <see cref="GrantOrScheduleAccess(string, string, string, bool, string?, string?)"/>, carrying the
    /// host's personal <paramref name="message"/> into the invitation it schedules
    /// (<see cref="Invitation.Message"/>). Unused when the account already exists: a grant sends no
    /// invitation email.
    /// </summary>
    public IObservable<SpaceInviteOutcome> GrantOrScheduleAccess(
        string nodePath, string email, string role, bool pin, string? invitedBy, string? note, string? message)
        => GrantOrScheduleAccess(nodePath, email, role, pin, invitedBy, note, message, locale: null);

    /// <summary>
    /// <see cref="GrantOrScheduleAccess(string, string, string, bool, string?, string?, string?)"/>, also
    /// carrying the language the invitation email is written in (<see cref="Invitation.Locale"/>, #7482).
    /// <c>null</c> or blank <paramref name="locale"/> is the INVITER's own language, read off their
    /// <see cref="AccessContext.Locale"/> HERE, on the caller's turn: the account lookup and the writes
    /// that follow run as System, whose context carries no language. Never the process culture.
    /// </summary>
    public IObservable<SpaceInviteOutcome> GrantOrScheduleAccess(
        string nodePath, string email, string role, bool pin, string? invitedBy, string? note, string? message,
        string? locale)
    {
        var normalizedEmail = email.Trim();
        // Refused, never saved: an entry that is not one plain address would wait for a sign-up that
        // cannot match it, and nobody would be told.
        if (!GroupInviteExtensions.IsPlainAddress(normalizedEmail))
            return Observable.Throw<SpaceInviteOutcome>(GroupInviteExtensions.InvalidAddress(accessService.ViewerLocale()));
        var emailLocale = InvitationLocale(locale, accessService);

        // Look up an existing account by email (one-shot initial snapshot) — as System, see AccountLookup.
        return meshService.Query<MeshNode>(AccountLookup(normalizedEmail))
            .Where(c => c.ChangeType == QueryChangeType.Initial)
            .Select(c => c.Items)
            .Take(1)
            .SelectMany(users =>
            {
                var existing = users.FirstOrDefault(u => EmailMatches(u, normalizedEmail));
                return existing is not null
                    ? GrantNow(existing.Id, nodePath, role, pin)
                    : ScheduleAndInvite(nodePath, normalizedEmail, role, pin, invitedBy, note, message, emailLocale);
            });
    }

    /// <summary>
    /// The language an invitation email is written in (#7482): the host's explicit pick when given,
    /// otherwise the host's own language off <paramref name="accessService"/>'s current context —
    /// always resolved to a supported tag (<see cref="Locales.Resolve"/>), never the process culture.
    /// </summary>
    /// <param name="requested">The host's pick, or null/blank for "my language".</param>
    /// <param name="accessService">The inviter's access service, read on the inviter's turn.</param>
    /// <returns>A tag from <see cref="Locales.Supported"/>.</returns>
    internal static string InvitationLocale(string? requested, AccessService accessService)
        => string.IsNullOrWhiteSpace(requested) ? accessService.ViewerLocale() : Locales.Resolve(requested);

    /// <summary>
    /// The read that resolves an invitee's account from their email — issued as
    /// <see cref="WellKnownUsers.System"/>, whoever is inviting (#4309).
    ///
    /// <para><b>Why not as the caller.</b> A path-less <c>nodeType:User</c> query is pinned to the
    /// <c>auth</c> mirror (<see cref="UserNodeType"/>'s routing rule), and on Postgres that one schema is
    /// row-level-filtered by the caller's grants there. A signed-in Space or group admin holds no grant
    /// on <c>auth</c> unless the deployment granted <c>Public</c> on it — so, as the caller, the lookup
    /// answered <b>0</b> for an account that exists, the flow took the "not on the system yet" branch,
    /// and an existing user received an Invitation instead of the grant (measured on the control
    /// instance, 2026-09-14: <c>nodeType:User</c> → 0 as a platform admin; <c>path:rbuergi
    /// nodeType:User</c> → 1). The in-memory provider hides this: <see cref="UserNodeType"/>'s own
    /// access rule reads every root User node for any authenticated caller, so the identical code was
    /// correct on every adapter a unit test uses.</para>
    ///
    /// <para><b>Why System is the right identity, not a wider grant.</b> This read is identity
    /// resolution, the same infrastructure case as <c>UserIdentityCache.DirectoryQuery</c> and the
    /// developer-login page (MeshWeaver.Plugins#712): it exists to turn an email into a partition id so
    /// the grant can be addressed. Nothing the caller could not already learn is disclosed — the only
    /// thing that reaches them is the <see cref="SpaceInviteOutcome"/> the feature has always returned,
    /// and the grant that follows still runs as the caller and is still refused where they hold no
    /// rights. Granting <c>Public</c> on <c>auth</c> would instead let every signed-in user enumerate
    /// every account, which is exactly what the mirror's filter is for.</para>
    ///
    /// <para>Stamped on the REQUEST (<see cref="MeshQueryRequest.AsSystem"/>) rather than opened as an
    /// ambient scope, so the identity covers the read alone: everything composed on its result — the
    /// grant, the membership — keeps the subscriber's own identity.</para>
    /// </summary>
    /// <param name="email">The invitee's email, already trimmed.</param>
    /// <returns>The lookup request, viewer = System.</returns>
    public static MeshQueryRequest AccountLookup(string email)
        => MeshQueryRequest.FromQuery($"nodeType:User content.email:{email}").AsSystem();

    private IObservable<SpaceInviteOutcome> GrantNow(string userId, string spacePath, string role, bool pin)
    {
        // The grant runs under the caller's identity (the inviting admin has rights on the Space).
        var grant = EventSubscriptionOps.Grant(meshService, userId, spacePath, role);
        // The pin is a write on the INVITEE's partition root — their own User node — which the
        // inviting admin holds no rights on (UserNodeType's update rule admits the user themself and
        // portal identities, nobody else). It is the same write the deferred path performs as System
        // in EventSubscriptionRunner.BuildContinuation; the immediate path runs it the same way, so an
        // invite that grants NOW does not fail on the pin after the grant has already landed.
        // RunAsSystem seals the scope to the pin's own Subscribe (#1790); the grant before it and the
        // outcome after it stay under the caller.
        var effect = pin
            ? grant.SelectMany(g => accessService
                .RunAsSystem(() => EventSubscriptionOps.Pin(hub, userId, spacePath))
                .Select(_ => g))
            : grant;
        return effect.Select(_ =>
        {
            logger?.LogInformation("Granted {Role} on {Space} to existing user {User}", role, spacePath, userId);
            return SpaceInviteOutcome.Granted;
        });
    }

    private IObservable<SpaceInviteOutcome> ScheduleAndInvite(
        string spacePath, string email, string role, bool pin, string? invitedBy, string? note, string? message,
        string locale)
    {
        var subscription = new EventSubscription
        {
            // Deterministic id per invitee+space → a re-invite upserts the SAME subscription (idempotent)
            // instead of piling up duplicate pending grants.
            Id = $"grant_{Slug(email)}_{Slug(spacePath)}",
            TriggerType = EventTriggerType.NodeChange,
            TriggerNodeType = "User",
            TriggerKind = MeshChangeKind.Created,
            MatchField = "email",
            MatchValue = email,
            ContinuationType = EventContinuationType.GrantSpaceAccess,
            TargetPath = spacePath,
            Role = role,
            Pin = pin,
            CreatedBy = invitedBy,
        };
        var invitation = new MeshNode(Slug(email), InvitationNodeType.Namespace)
        {
            NodeType = InvitationNodeType.NodeType,
            Name = $"Invitation {email}",
            // SpacePath (structured) drives the space-aware invite email + the settings-tab list;
            // the grant itself lands on sign-up via the EventSubscription above.
            Content = new Invitation
            {
                Email = email, InvitedBy = invitedBy, Note = note, SpacePath = spacePath,
                Message = string.IsNullOrWhiteSpace(message) ? null : message.Trim(),
                Locale = locale,
            },
        };

        // Both writes land in the Admin partition → system identity, constructed inside the scope.
        // Both are upserts keyed by a deterministic id/slug, so a re-invite overwrites rather than
        // duplicating. The existing InvitationEmailSender emails the Pending invitation.
        // 🚨 RunAsSystem, never Observable.Using (#1790): impersonation is an AsyncLocal
        // store/restore pair, and Observable.Using splits the two across threads — the caller who
        // subscribes is left running as System, and the write's terminating thread is handed the
        // caller's identity. RunAsSystem opens the scope across the cold writes' Subscribe (where
        // each eager-captures its identity) and closes it on the way out of that same Subscribe.
        return accessService.RunAsSystem(() =>
                EventSubscriptionOps.CreateSubscription(meshService, subscription)
                    .SelectMany(_ => meshService.CreateOrUpdateNode(invitation)))
            .Select(_ =>
            {
                logger?.LogInformation("Invited {Email} to {Space} ({Role}); grant scheduled on sign-up", email, spacePath, role);
                return SpaceInviteOutcome.Invited;
            });
    }

    private bool EmailMatches(MeshNode userNode, string email)
    {
        var actual = EventSubscriptionOps.ReadContentField(userNode, "email", hub.JsonSerializerOptions);
        return string.Equals(actual, email, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A node-id slug from a string — lower-case, trimmed, non-alphanumerics → <c>_</c>.
    /// For an email this matches the effective <c>InvitationService</c> path (which trims the email
    /// before <c>Slugify</c>), so a re-invite lands on the SAME invitation node.</summary>
    internal static string Slug(string email) =>
        new(email.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
}
