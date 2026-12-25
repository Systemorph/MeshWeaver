namespace MeshWeaver.Messaging;

/// <summary>
/// What a <c>ROUTER_TRAFFIC</c> record tells instance telemetry about itself: the ROLE the mesh hub had and
/// the NAME of the message type, and nothing else (<c>Doc/Architecture/InstanceTelemetry</c>).
///
/// <para>An error digest carries a log template and never a logged value, so every router report of an
/// instance shared one signature and two call sites read as one (MeshWeaver#10150). The logged
/// <c>{MessageType}</c> cannot be shipped instead: for a NACK it also holds two addresses and a failure
/// reason. The detector therefore states the shippable part itself, in the record's event name, and the
/// reader accepts only a known role and plain type identifiers. An address, a path, an id with a separator
/// or a payload does not parse.</para>
/// </summary>
public static class RouterTrafficReport
{
    /// <summary>What the event name of a router-traffic record starts with.</summary>
    public const string EventNamePrefix = "MeshWeaver.RouterTraffic:";

    /// <summary>The longest type name accepted.</summary>
    public const int MaxTypeNameLength = 120;

    /// <summary>The event name of a record about <paramref name="messageType"/> in <paramref name="role"/>.</summary>
    /// <param name="role">What <see cref="RouterTrafficRule.RoleOf(string?, string?, object?, bool)"/> answered.</param>
    /// <param name="messageType">The CLR type of the message, or null when there is none.</param>
    /// <param name="failedMessageType">For a NACK: the CLR type of the message it is about, when known.</param>
    /// <returns>The event name, or null when a part has no shippable form.</returns>
    public static string? EventNameOf(string role, Type? messageType, Type? failedMessageType = null)
    {
        if (NameOf(messageType) is not { } name)
            return null;
        var eventName = $"{EventNamePrefix}{role}:{name}{(NameOf(failedMessageType) is { } failed ? "/" + failed : "")}";
        return Read(eventName) is null ? null : eventName;
    }

    /// <summary>The role and the message type (<c>Type</c>, or <c>DeliveryFailure/FailedType</c>) an event name states.</summary>
    /// <param name="eventName">The event name of a log record.</param>
    /// <returns>Both names, or null when the event name is not exactly of this form.</returns>
    public static (string Role, string MessageType)? Read(string? eventName)
    {
        if (eventName is null || !eventName.StartsWith(EventNamePrefix, StringComparison.Ordinal))
            return null;
        var parts = eventName[EventNamePrefix.Length..].Split(':');
        if (parts is not [("sender" or "target" or "sender AND target") and var role, var message])
            return null;
        var names = message.Split('/');
        return names.Length <= 2 && names.All(IsTypeName) ? (role, message) : null;
    }

    // A generic type's name ends in its arity (`1), which is no part of an identifier.
    private static string? NameOf(Type? type) => type?.Name.Split('`')[0] is { } name && IsTypeName(name) ? name : null;

    private static bool IsTypeName(string name) =>
        name.Length is > 0 and <= MaxTypeNameLength
        && (char.IsAsciiLetter(name[0]) || name[0] == '_')
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
}
