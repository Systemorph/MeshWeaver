using System.Text.Json;
using MeshWeaver.Mesh.Security;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// A declared point read's expiry is an INSTANT, and an expiry written without an offset is UTC —
/// never the zone of whichever host evaluates it (MeshWeaver#9205).
///
/// <para>Measured: <see cref="FollowedSubscriptionOwnerIdentityTest"/> writes its expiry as
/// <c>UtcNow.Date.AddDays(1).ToString("O")</c>, which carries no offset. Read in the host's zone, that
/// is tomorrow's LOCAL midnight; on a host at UTC+1 it is today 23:00 UTC, so in the hour between
/// 23:00 and 24:00 UTC the link was already expired and the test's precondition read was refused
/// (<c>lacks Read permission</c>) — while every UTC pod and CI runner admitted the same node.</para>
///
/// <para>🚨 On a UTC host the pre-fix parse gives the same instants, so these cases only discriminate
/// on a host whose zone is not UTC (a developer Mac). Negative control, run with the fix reverted:
/// <c>TZ=Europe/Zurich</c> or <c>TZ=Pacific/Kiritimati</c> reds the first offset-less case,
/// <c>TZ=Pacific/Pago_Pago</c> (UTC-11) reds both; <c>TZ=UTC</c> stays green.</para>
/// </summary>
public class DeclaredPointReadExpiryZoneTest
{
    private static readonly PointReadDeclaration Declaration = new()
    {
        SubjectProperty = "subject",
        Namespace = "w",
        RevokedProperty = "revokedAt",
        ExpiresProperty = "expiresAt",
        Areas = [""],
    };

    private static JsonElement Content(string expiresAt)
        => JsonSerializer.SerializeToElement(new { subject = "subject-x", expiresAt });

    private static readonly DateTimeOffset Midnight = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Half an hour before UTC midnight, an offset-less expiry AT that midnight still admits — in every host zone.</summary>
    [Fact]
    public void AnOffsetlessExpiry_IsUtc_SoItHasNotExpiredBeforeUtcMidnight()
    {
        var admission = DeclaredPointRead.Admission(Declaration, Content("2026-01-01T00:00:00.0000000"), Midnight.AddMinutes(-30));

        Assert.NotNull(admission);
        Assert.Equal("subject-x", admission.Subject);
        Assert.Equal(Midnight, admission.Until);
        Assert.Equal(TimeSpan.Zero, admission.Until!.Value.Offset);
    }

    /// <summary>Half an hour after UTC midnight, the same expiry has passed — in every host zone.</summary>
    [Fact]
    public void AnOffsetlessExpiry_IsUtc_SoItHasExpiredAfterUtcMidnight()
        => Assert.Null(DeclaredPointRead.Admission(Declaration, Content("2026-01-01T00:00:00.0000000"), Midnight.AddMinutes(30)));

    /// <summary>An expiry that names its offset keeps it: 01:00+01:00 is UTC midnight.</summary>
    [Fact]
    public void AnExpiryWithAnOffset_KeepsItsOffset()
    {
        Assert.NotNull(DeclaredPointRead.Admission(Declaration, Content("2026-01-01T01:00:00+01:00"), Midnight.AddMinutes(-30)));
        Assert.Null(DeclaredPointRead.Admission(Declaration, Content("2026-01-01T01:00:00+01:00"), Midnight.AddMinutes(30)));
    }
}
