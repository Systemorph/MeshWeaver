using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Updates.Test;

/// <summary>
/// 🚨 A boot feed read the registry could not serve is DEFERRED on a bounded clock, and says so at
/// the level that matches (#9873).
///
/// <para><b>The defect:</b> the boot reconcile's deferral — record PENDING, one admin bell, drain on
/// the next successful feed read — logged at Error and named only "a catalog open, an install" as
/// the drain. With the safety net on (default 30 min) every tick reads the feed and drains the
/// pending marker, so the failure heals by itself; logging it as an Error made every one-off
/// registry blip an instance error signature, a triage item and an issue.</para>
///
/// <para><b>The rule since the fix:</b> a TRANSIENT fault with the safety net on ⇒ Warning naming the
/// bound; safety net off, or a DEFINITE refusal (401/403 — no read drains it until a key or grant is
/// fixed) ⇒ Error, because nothing then bounds the wait.</para>
/// </summary>
public class ADeferredBootFeedReadIsBoundedTest
{
    /// <summary>Default options: the safety net bounds the deferral, so it is a Warning.</summary>
    [Fact]
    public void WithTheSafetyNetOnTheDeferralIsAWarningNamingTheBound()
    {
        var interval = new PluginCatalogOptions().ReconcileSafetyNetInterval;
        Assert.True(interval > TimeSpan.Zero, "the safety net is on by default");

        Assert.Equal(LogLevel.Warning, RegistryUpdateReconciler.DeferralLogLevel(interval, transient: true));
        Assert.Contains("safety-net pass reads it within", RegistryUpdateReconciler.DeferralDrain(interval));
    }

    /// <summary>NEGATIVE CONTROL: with the safety net off nothing bounds the wait — it stays an Error.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void WithTheSafetyNetOffTheDeferralStaysAnError(int minutes)
    {
        var interval = TimeSpan.FromMinutes(minutes);
        Assert.Equal(LogLevel.Error, RegistryUpdateReconciler.DeferralLogLevel(interval, transient: true));
        Assert.Contains("safety net is disabled", RegistryUpdateReconciler.DeferralDrain(interval));
    }

    /// <summary>NEGATIVE CONTROL: a definite refusal is not healed by any later read — it stays an
    /// Error even with the safety net on, and the classifier really calls a 401 definite.</summary>
    [Fact]
    public void ADefiniteRefusalStaysAnError()
    {
        var interval = new PluginCatalogOptions().ReconcileSafetyNetInterval;
        Assert.Equal(LogLevel.Error, RegistryUpdateReconciler.DeferralLogLevel(interval, transient: false));
        Assert.False(RegistryUpdateReconciler.ShouldRetryFeedRead(
            new RegistryResponseException(System.Net.HttpStatusCode.Unauthorized, "unauthorized")));
        Assert.True(RegistryUpdateReconciler.ShouldRetryFeedRead(
            new RegistryResponseException(System.Net.HttpStatusCode.ServiceUnavailable, "retry shortly")));
    }
}
