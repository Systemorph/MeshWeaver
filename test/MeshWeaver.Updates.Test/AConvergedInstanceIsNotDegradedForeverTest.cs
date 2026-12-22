using MeshWeaver.PluginCatalog;
using Xunit;

namespace MeshWeaver.Updates.Test;

/// <summary>
/// 🚨 An instance that CONVERGED reads converged (#9874).
///
/// <para><b>The defect:</b> the bundle-adoption ledger judged <c>/health</c> → <c>bundle_adoption</c>
/// over its whole history. A package that missed at boot and was fully adopted by a later attempt
/// (the held-NodeType retry, a module-published broadcast, the safety-net pass) stayed a MISS for the
/// life of the process, so an instance read Degraded for good — and a NEW miss then hid behind the
/// same status. Reported on an estate instance with 20 misses across sealed bundles.</para>
///
/// <para><b>The rule since the fix:</b> a later attempt for the same package and registry SUPERSEDES
/// the earlier one; the status is judged on each package's LATEST attempt, and the line still counts
/// the misses that were resolved so the history stays readable.</para>
/// </summary>
public class AConvergedInstanceIsNotDegradedForeverTest
{
    private const string Registry = "https://registry.example.com";

    /// <summary>A boot miss that a later attempt adopted in full is history, not state.</summary>
    [Fact]
    public void ALaterFullAdoptionResolvesTheBootMiss()
    {
        var ledger = new BundleAdoptionLedger();
        ledger.Record(new BundleAdoptionOutcome("Hosting", BundleAdoptionKind.Adopted, Registry, Adopted: 60, Offered: 64));
        ledger.Record(new BundleAdoptionOutcome("Underwriting", BundleAdoptionKind.Adopted, Registry, Adopted: 1, Offered: 9));
        Assert.Equal(2, ledger.Misses.Count);

        ledger.Record(new BundleAdoptionOutcome("Hosting", BundleAdoptionKind.Adopted, Registry + "/", Adopted: 64, Offered: 64));
        ledger.Record(new BundleAdoptionOutcome("underwriting", BundleAdoptionKind.Adopted, Registry, Adopted: 9, Offered: 9));

        Assert.Empty(ledger.Misses);
        var line = ledger.Describe();
        Assert.Contains("no misses", line);
        Assert.Contains("2 earlier miss(es) resolved by a later attempt", line);
        Assert.Equal(4, ledger.Outcomes.Count);
    }

    /// <summary>NEGATIVE CONTROL: a package whose LATEST attempt still misses stays a miss, by name —
    /// and a miss of ANOTHER package is not hidden by one that converged.</summary>
    [Fact]
    public void AMissThatPersistsOrIsNewStaysAMiss()
    {
        var ledger = new BundleAdoptionLedger();
        ledger.Record(new BundleAdoptionOutcome("Hosting", BundleAdoptionKind.Adopted, Registry, Adopted: 64, Offered: 64));
        ledger.Record(new BundleAdoptionOutcome("Reinsurance", BundleAdoptionKind.Adopted, Registry, Adopted: 27, Offered: 27));
        ledger.Record(new BundleAdoptionOutcome("Hosting", BundleAdoptionKind.Adopted, Registry, Adopted: 60, Offered: 64));
        ledger.Record(new BundleAdoptionOutcome("Reinsurance", BundleAdoptionKind.Adopted, Registry, Adopted: 26, Offered: 27));
        ledger.Record(new BundleAdoptionOutcome("Reinsurance", BundleAdoptionKind.Adopted, Registry, Adopted: 26, Offered: 27));

        Assert.Equal(new[] { "Hosting", "Reinsurance" }, ledger.Misses.Select(m => m.PluginId).ToArray());
        var line = ledger.Describe();
        Assert.Contains("2 MISS(es)", line);
        Assert.Contains("Hosting: adopted only 60/64", line);
    }

    /// <summary>The same package from a DIFFERENT registry is a different lane: a success there does
    /// not resolve a miss here.</summary>
    [Fact]
    public void ASuccessFromAnotherRegistryDoesNotResolveTheMiss()
    {
        var ledger = new BundleAdoptionLedger();
        ledger.Record(new BundleAdoptionOutcome("Hosting", BundleAdoptionKind.NotAdvertised, Registry));
        ledger.Record(new BundleAdoptionOutcome("Hosting", BundleAdoptionKind.Adopted, "https://other.example.com", Adopted: 4, Offered: 4));

        Assert.Single(ledger.Misses);
    }
}
