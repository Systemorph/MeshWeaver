using System;
using MeshWeaver.Messaging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// The query boundary's lock-verdict availability failure is told in the READER's language, the
/// budget formatted in that language's culture (catalog key <c>accountLock.verdictUnavailable</c>).
/// The control: the key exists in both catalogs, so neither answer is the English fallback.
/// </summary>
public class AccountLockVerdictLocalizedTest
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(2.5);

    [Fact]
    public void English_NamesTheAccount_AndFormatsTheBudgetWithAPoint()
    {
        var text = MeshService.LockVerdictUnavailable("lock-leaver", Budget, "en");
        Assert.Contains("'lock-leaver'", text);
        Assert.Contains("2.5 s", text);
        Assert.Contains("could not be established", text);
        Assert.DoesNotContain("{", text);
    }

    [Fact]
    public void German_IsTranslated_AndFormatsTheBudgetWithAComma()
    {
        var text = MeshService.LockVerdictUnavailable("lock-leaver", Budget, "de");
        Assert.Contains("'lock-leaver'", text);
        Assert.Contains("2,5 s", text);
        Assert.Contains("gesperrt", text);
        Assert.DoesNotContain("could not be established", text);
        Assert.DoesNotContain("{", text);
    }

    [Fact]
    public void TheKey_IsInBothCatalogs()
    {
        Assert.Contains("accountLock.verdictUnavailable", LocalizationCatalog.KeysFor("en"));
        Assert.Contains("accountLock.verdictUnavailable", LocalizationCatalog.KeysFor("de"));
        Assert.Contains("accountLock.refused.commit", LocalizationCatalog.KeysFor("de"));
    }
}
