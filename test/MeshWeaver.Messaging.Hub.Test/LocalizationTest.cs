using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace MeshWeaver.Messaging.Hub.Test;

/// <summary>
/// Pins the per-viewer TEXT seam — the twin of <see cref="DisplayTimeTest"/>. Covers the two
/// lookup shapes (the string catalog for markup/inline literals, the <see cref="TranslationAttribute"/>
/// for declarations), the shared language-resolution rule, and — most importantly — the
/// COMPLETENESS of every shipped language against the English key list.
/// </summary>
public class LocalizationTest
{
    /// <summary>
    /// The catalogs must actually be embedded and parseable. Without this, every other assertion
    /// here would still pass on the key-fallback path while the real UI silently rendered raw
    /// keys — an embedded-resource name typo is invisible at compile time.
    /// </summary>
    [Fact]
    public void EnglishCatalog_IsLoaded()
    {
        LocalizationCatalog.Keys.Should().NotBeEmpty(
            "the English catalog must be embedded as MeshWeaver.Messaging.Localization.strings.en.json");
        LocalizationCatalog.Get("common.save", "en").Should().Be("Save");
    }

    /// <summary>
    /// THE guard for this feature: every language we ship must cover the full English key list.
    /// A key added to the UI without a translation fails here rather than surfacing to a German
    /// user as a raw <c>chat.new</c> token.
    /// </summary>
    [Theory]
    [MemberData(nameof(NonDefaultLocales))]
    public void EveryShippedLanguage_CoversEveryEnglishKey(string locale)
    {
        var missing = LocalizationCatalog.Keys
            .Except(LocalizationCatalog.KeysFor(locale))
            .OrderBy(k => k, System.StringComparer.Ordinal)
            .ToArray();

        missing.Should().BeEmpty(
            "every key in strings.en.json needs a translation in strings.{0}.json; missing: {1}",
            locale, string.Join(", ", missing));
    }

    /// <summary>
    /// 🚨 No catalog may declare a key TWICE — and this must read the RAW resource, because every
    /// other assertion in this file runs on the LOADED catalog, where a duplicate is already gone.
    ///
    /// <para><see cref="LocalizationCatalog"/> loads with <c>builder[property.Name] = …</c>, a
    /// dictionary assignment, so a repeated key silently overwrites and the collapsed catalog looks
    /// perfect. Completeness, orphan and plural-pair checks all pass over the survivor. That is
    /// exactly how <c>chat.modelStreamFaulted</c> and <c>chat.modelStreamStalled</c> came to be
    /// declared twice in BOTH strings.en.json and strings.de.json — 1048 raw pairs collapsing to
    /// 1046 — with nothing red for two commits.</para>
    ///
    /// <para>It was harmless only by luck: the two copies happened to carry equal text, one written
    /// with literal characters and one <c>\u</c>-escaped. Had they differed, the winner would have
    /// been decided by parser order, and editing the copy a reader happened to find would have
    /// changed nothing at all — the "two homes drift" failure, inside a single file.</para>
    /// </summary>
    [Theory]
    [MemberData(nameof(AllLocales))]
    public void NoCatalogDeclaresAKeyTwice(string locale)
    {
        var resourceName = $"MeshWeaver.Messaging.Localization.strings.{locale}.json";
        using var stream = typeof(LocalizationCatalog).Assembly.GetManifestResourceStream(resourceName);
        stream.Should().NotBeNull($"{resourceName} must be embedded");

        using var document = JsonDocument.Parse(stream!);
        var duplicates = document.RootElement.EnumerateObject()
            .GroupBy(p => p.Name, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => $"{g.Key} (x{g.Count()})")
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();

        duplicates.Should().BeEmpty(
            "strings.{0}.json declares {1} key(s) more than once; a duplicate is resolved by parser "
            + "order and editing one copy leaves the other standing: {2}",
            locale, duplicates.Length, string.Join(", ", duplicates));
    }

    /// <summary>
    /// The reverse direction: a key that exists ONLY in a translation is dead weight (usually a
    /// leftover after the English string was renamed or removed), and it silently never renders.
    /// </summary>
    [Theory]
    [MemberData(nameof(NonDefaultLocales))]
    public void NoTranslationHasOrphanKeys(string locale)
    {
        var orphans = LocalizationCatalog.KeysFor(locale)
            .Except(LocalizationCatalog.Keys)
            .OrderBy(k => k, System.StringComparer.Ordinal)
            .ToArray();

        orphans.Should().BeEmpty(
            "strings.{0}.json has keys with no English counterpart: {1}",
            locale, string.Join(", ", orphans));
    }

    /// <summary>
    /// Plural keys come in <c>.one</c>/<c>.other</c> pairs — half a pair renders the raw key for
    /// exactly one count value, which is the kind of gap that reaches production.
    /// </summary>
    [Fact]
    public void PluralKeys_ComeInCompletePairs()
    {
        var pluralRoots = LocalizationCatalog.Keys
            .Where(k => k.EndsWith(".one") || k.EndsWith(".other"))
            .Select(k => k[..k.LastIndexOf('.')])
            .Distinct()
            .ToArray();

        foreach (var root in pluralRoots)
        {
            LocalizationCatalog.Keys.Should().Contain($"{root}.one");
            LocalizationCatalog.Keys.Should().Contain($"{root}.other");
        }
    }

    /// <summary>
    /// 🚨 A PERSISTED key must use NAMED placeholders. <c>activity.*</c> (a transcript line, #3236)
    /// and <c>notification.*</c> (a bell row, #4373), and the sentences of a reboot, uninstall or reload request
    /// (<c>reboot.*</c>, <c>uninstall.*</c>, <c>reload.*</c> — RebootText, #7322/#9116), are written with no viewer in scope and
    /// resolved when somebody reads them, which is why their arguments are stored by NAME: a row
    /// written months ago must still bind correctly to a template a translator has since reordered.
    ///
    /// <para>The failure this catches is silent and user-visible in both directions.
    /// <see cref="LocalizationCatalog.GetNamed"/> only replaces <c>{identifier}</c>, so a positional
    /// <c>{0}</c> in one of these namespaces reaches the reader LITERALLY — and
    /// <see cref="LocalizationCatalog.Get"/>'s <c>string.Format</c> only replaces <c>{0}</c>, so the
    /// mistake is invisible to every other assertion here. Both notification blocks that already had
    /// keys were written positionally and resolved at WRITE time, which is exactly how they came to
    /// render English for every viewer.</para>
    /// </summary>
    [Theory]
    [MemberData(nameof(AllLocales))]
    public void PersistedNamespaces_UseNamedPlaceholders(string locale)
    {
        var positional = new System.Text.RegularExpressions.Regex(@"\{[0-9]+\}");
        var offenders = LocalizationCatalog.KeysFor(locale)
            .Where(k => k.StartsWith("activity.", StringComparison.Ordinal)
                        || k.StartsWith("notification.", StringComparison.Ordinal)
                        || k.StartsWith("reboot.", StringComparison.Ordinal)
                        || k.StartsWith("uninstall.", StringComparison.Ordinal)
                        || k.StartsWith("reload.", StringComparison.Ordinal))
            .Where(k => positional.IsMatch(LocalizationCatalog.Get(k, locale)))
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToArray();

        offenders.Should().BeEmpty(
            "keys under activity.*, notification.*, reboot.*, uninstall.* and reload.* are PERSISTED with their arguments and resolved "
            + "at read time, so their placeholders must be named ({{name}}), not positional ({{0}}) — "
            + "a positional one reaches the reader literally; in strings.{0}.json: {1}",
            locale, string.Join(", ", offenders));
    }

    [Theory]
    // Exact matches.
    [InlineData("de", "de")]
    [InlineData("en", "en")]
    // Region variants fall back to the primary subtag — one German serves DE, AT and CH.
    [InlineData("de-CH", "de")]
    [InlineData("de-AT", "de")]
    // POSIX and weighted Accept-Language shapes both normalize.
    [InlineData("de_DE.UTF-8", "de")]
    [InlineData("de-CH;q=0.9", "de")]
    // Unsupported / empty → English, never a throw and never null.
    [InlineData("fr", "en")]
    [InlineData("zz-ZZ", "en")]
    [InlineData("", "en")]
    [InlineData(null, "en")]
    public void Resolve_FallsBackThroughPrimarySubtagToEnglish(string? requested, string expected)
        => Locales.Resolve(requested).Should().Be(expected);

    /// <summary>
    /// <see cref="Locales.TryMatch"/> must keep "unsupported" distinguishable from "English" —
    /// the write-once profile population depends on that distinction so it never pins a profile
    /// to a language we would only render in English anyway.
    /// </summary>
    [Fact]
    public void TryMatch_DistinguishesUnsupportedFromEnglish()
    {
        Locales.TryMatch("fr").Should().BeNull();
        Locales.TryMatch("en").Should().Be("en");
        Locales.TryMatch("de-CH").Should().Be("de");
    }

    // ---- Accept-Language: the ONLY language statement an anonymous visitor makes ----------

    /// <summary>
    /// <see cref="Locales.Negotiate"/> is what makes "the viewer's language wins for chrome" mean
    /// anything for an ANONYMOUS visitor — the audience a paywall, an invite or a public course page
    /// exists for, who has no profile to read a preference from. It must fold region variants onto
    /// the primary subtag EXACTLY as <see cref="Locales.TryMatch"/> does (the product and the plugins
    /// both match on the primary subtag; agreeing by construction is the whole point of putting the
    /// rule here), and it must honour the header's weights rather than its textual order.
    /// </summary>
    [Theory]
    // The paywall case: a British visitor on a German course page gets ENGLISH chrome.
    [InlineData("en-GB", "en")]
    [InlineData("en-US,en;q=0.9", "en")]
    // The mirror.
    [InlineData("de", "de")]
    [InlineData("de-CH", "de")]
    [InlineData("de-CH,de;q=0.9,en;q=0.8", "de")]
    // Weight beats textual order — "en" is listed first but explicitly less preferred.
    [InlineData("en;q=0.8,de;q=0.9", "de")]
    // Languages we don't ship are skipped, not treated as a match that blocks the next candidate.
    [InlineData("fr-FR,fr;q=0.9,de;q=0.8", "de")]
    [InlineData("zh-CN,ja;q=0.9,en-GB;q=0.7", "en")]
    // A malformed weight must not discard a preference the browser genuinely stated.
    [InlineData("de;q=nonsense", "de")]
    [InlineData("de;q=", "de")]
    // Whitespace and casing are header noise, not meaning.
    [InlineData("  DE-ch ;q=0.9 ", "de")]
    public void Negotiate_PicksTheHighestWeightedSupportedLanguage(string header, string expected)
        => Locales.Negotiate(header).Should().Be(expected);

    /// <summary>
    /// The null cases, kept apart because they are the ones that must NOT become "en": an
    /// unresolvable header has to stay distinguishable from an explicit request for English, so a
    /// better answer arriving later (a profile that loads a moment afterwards) is not shadowed by a
    /// guess. Same contract as <see cref="Locales.TryMatch"/>.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    // Nothing we ship.
    [InlineData("fr-FR,fr;q=0.9")]
    [InlineData("zz-ZZ")]
    // "*" is an ABSENCE of preference (curl, many bots). Matching it would pin every such caller to
    // whichever language happens to head Locales.Supported.
    [InlineData("*")]
    [InlineData("*;q=0.5")]
    // q=0 is an explicit REFUSAL of that language, not a weak preference for it.
    [InlineData("de;q=0")]
    [InlineData("de;q=0,en;q=0")]
    // Garbage must degrade to "we know nothing", never to a throw.
    [InlineData(",,,")]
    [InlineData(";q=0.9")]
    public void Negotiate_ReturnsNullWhenTheBrowserAskedForNothingWeShip(string? header)
        => Locales.Negotiate(header).Should().BeNull();

    /// <summary>
    /// A refusal must not suppress the next acceptable candidate — <c>q=0</c> removes one language
    /// from consideration, it does not end the negotiation.
    /// </summary>
    [Fact]
    public void Negotiate_SkipsARefusedLanguageAndKeepsLooking()
        => Locales.Negotiate("de;q=0,en;q=0.5").Should().Be("en");

    [Fact]
    public void MissingKey_FallsBackToEnglishThenToTheKeyItself()
    {
        // Present in English, absent from a hypothetical gap → English text.
        LocalizationCatalog.Get("common.save", "fr").Should().Be("Save");
        // Absent everywhere → the key surfaces, so the gap is visible rather than blank.
        LocalizationCatalog.Get("no.such.key.exists", "de").Should().Be("no.such.key.exists");
    }

    [Fact]
    public void Get_AppliesPositionalArguments()
        => LocalizationCatalog.Get("chat.sendFailed", "en", "boom")
            .Should().Be("Couldn't send your message: boom");

    /// <summary>
    /// Placeholder/argument mismatches must degrade to readable text, never throw — this runs on
    /// the render path, where an exception takes out the whole view. Both directions matter: a
    /// translator dropping a <c>{0}</c>, and a call site passing fewer args than the template uses.
    /// </summary>
    [Fact]
    public void Get_PlaceholderArgumentMismatch_DoesNotThrow()
    {
        Action tooManyArgs = () => LocalizationCatalog.Get("common.save", "en", "unused");
        tooManyArgs.Should().NotThrow();

        Action tooFewArgs = () => LocalizationCatalog.Get("chat.sendFailed", "en");
        tooFewArgs.Should().NotThrow();

        // Extra args are ignored; a template used with no args stays unformatted rather than
        // throwing, so the worst case is a visible "{0}" instead of a broken page.
        LocalizationCatalog.Get("common.save", "en", "unused").Should().Be("Save");
        LocalizationCatalog.Get("chat.sendFailed", "en")
            .Should().Be("Couldn't send your message: {0}");
    }

    /// <summary>
    /// The area-availability frames NamedAreaView renders when a view gives up (MeshWeaver.Plugins)
    /// were once hard-coded English for every viewer. Pins that each one is a real translation in
    /// German — not the English fallback — and that the technical identifiers (area path, budget,
    /// retry count) pass through as positional arguments in BOTH languages, so a translator dropping
    /// a placeholder shows up here instead of as a frame that silently loses the path.
    /// </summary>
    [Theory]
    [InlineData("error.areaUnavailableRecycled", 2)]
    [InlineData("error.areaUnavailableNotAddressable", 2)]
    [InlineData("error.areaNotFoundDetail", 2)]
    [InlineData("error.areaUnavailable", 0)]
    [InlineData("error.viewInitFailed", 0)]
    [InlineData("error.loadingArea", 0)]
    public void AreaAvailabilityFrames_AreTranslatedAndCarryTheirArguments(string key, int argCount)
    {
        var args = Enumerable.Range(0, argCount).Select(i => (object?)$"ARG{i}").ToArray();
        var en = LocalizationCatalog.Get(key, "en", args);
        var de = LocalizationCatalog.Get(key, "de", args);

        en.Should().NotBe(key, "the key must exist in the English catalog");
        de.Should().NotBe(en, "German must be a translation, not the English fallback");
        foreach (var arg in args)
        {
            en.Should().Contain((string)arg!);
            de.Should().Contain((string)arg!);
        }
    }

    [Theory]
    [InlineData(1, "en", "1 message")]
    [InlineData(3, "en", "3 messages")]
    [InlineData(0, "en", "0 messages")]
    [InlineData(1, "de", "1 Nachricht")]
    [InlineData(3, "de", "3 Nachrichten")]
    public void Plural_SelectsOneOrOtherPerLanguage(int count, string locale, string expected)
        => LocalizationCatalog.Plural("plural.message", count, locale).Should().Be(expected);

    [Fact]
    public void AccessServiceExtension_ResolvesLanguageFromRequestContext()
    {
        var access = new AccessService();
        using (access.SwitchAccessContext(new AccessContext { ObjectId = "u", Locale = "de" }))
        {
            access.Localize("common.save").Should().Be("Speichern");
            access.ViewerLocale().Should().Be("de");
        }
    }

    [Fact]
    public void AccessServiceExtension_FallsBackToCircuitContext()
    {
        var access = new AccessService();
        access.SetHostIdentity(new AccessContext { ObjectId = "u", Locale = "de" });
        try
        {
            // No request-scoped context set → resolves from the circuit context.
            access.Localize("common.save").Should().Be("Speichern");
        }
        finally
        {
            access.SetHostIdentity(null);
        }
    }

    [Fact]
    public void AccessServiceExtension_NullServiceOrNoLocale_IsEnglish()
    {
        AccessService? none = null;
        none.Localize("common.save").Should().Be("Save");

        var access = new AccessService();
        access.Localize("common.save").Should().Be("Save");
    }

    // ---- [Translation] attribute lookup -------------------------------------------------

    private sealed record Sample
    {
        [Description("Display time zone (IANA)")]
        [Translation("de", "Anzeige-Zeitzone (IANA)")]
        public string? Translated { get; init; }

        [Description("English only")]
        public string? UntranslatedProperty { get; init; }

        public string? NoAttributesAtAll { get; init; }
    }

    [Theory]
    [InlineData("de", "Anzeige-Zeitzone (IANA)")]
    // A region variant picks up the primary-subtag translation.
    [InlineData("de-CH", "Anzeige-Zeitzone (IANA)")]
    // English (and any unsupported language) reads the [Description] as-is.
    [InlineData("en", "Display time zone (IANA)")]
    [InlineData("fr", "Display time zone (IANA)")]
    [InlineData(null, "Display time zone (IANA)")]
    public void LocalizedDescription_PrefersTranslationThenDescription(string? locale, string expected)
        => typeof(Sample).GetProperty(nameof(Sample.Translated))!
            .LocalizedDescription(locale).Should().Be(expected);

    [Fact]
    public void LocalizedDescription_WithoutTranslation_FallsBackToEnglishDescription()
        => typeof(Sample).GetProperty(nameof(Sample.UntranslatedProperty))!
            .LocalizedDescription("de").Should().Be("English only");

    /// <summary>
    /// No attributes at all → null, so the caller applies its own fallback chain
    /// ([Display] name, then the wordified member name) rather than getting an empty label.
    /// </summary>
    [Fact]
    public void LocalizedDescription_WithNoAttributes_IsNull()
        => typeof(Sample).GetProperty(nameof(Sample.NoAttributesAtAll))!
            .LocalizedDescription("de").Should().BeNull();

    /// <summary>
    /// The file browser's "collection cannot be opened / failed to load" messages carry the collection
    /// name (and the failure) as placeholders. Pin both languages: present, translated (German differs
    /// from English), and the placeholders survive translation and substitute.
    /// </summary>
    [Theory]
    [InlineData("files.collectionUnavailable", 1)]
    [InlineData("files.collectionLoadFailed", 2)]
    [InlineData("files.collectionLoadFailedPlain", 1)]
    [InlineData("files.renameFailedPlain", 1)]
    [InlineData("files.renameCopiedOnly", 1)]
    public void FileBrowserCollectionMessages_ExistInBothLanguagesWithPlaceholders(string key, int placeholders)
    {
        var args = new object?[] { "Pictures", "boom" }.Take(placeholders).ToArray();
        var en = LocalizationCatalog.Get(key, "en", args);
        var de = LocalizationCatalog.Get(key, "de", args);

        en.Should().NotBe(key).And.Contain("Pictures").And.NotContain("{0}");
        de.Should().NotBe(key).And.Contain("Pictures").And.NotContain("{0}");
        de.Should().NotBe(en, "the German text must be translated, not copied");
        if (placeholders == 2)
        {
            en.Should().Contain("boom");
            de.Should().Contain("boom").And.NotContain("{1}");
        }
    }

    /// <summary>
    /// #8978: the feedback-lifecycle bell notice (MeshWeaver.Plugins Feedback/Feedback,
    /// <c>FeedbackLifecycleRules.Notice</c>) is written with these keys and a named
    /// <c>{summary}</c> argument. Without catalog entries every viewer read the stored English
    /// fallback. Each key resolves in both languages, the German text is a translation, and the
    /// named placeholder binds (a missing one would reach the reader as a literal or a gap).
    /// </summary>
    [Theory]
    [InlineData("feedback.lifecycle.notice.title", false)]
    [InlineData("feedback.lifecycle.notice.received", true)]
    [InlineData("feedback.lifecycle.notice.held", true)]
    [InlineData("feedback.lifecycle.notice.triaged", true)]
    [InlineData("feedback.lifecycle.notice.implementing", true)]
    [InlineData("feedback.lifecycle.notice.implemented", true)]
    public void FeedbackLifecycleNotice_IsInBothLanguages_WithItsNamedSummary(string key, bool takesSummary)
    {
        var args = new Dictionary<string, object> { ["summary"] = "\"Export broken\"" };
        var en = LocalizationCatalog.GetNamed(key, "en", args, fallback: "FALLBACK");
        var de = LocalizationCatalog.GetNamed(key, "de", args, fallback: "FALLBACK");

        en.Should().NotBe("FALLBACK", "the key must be in the English catalog");
        de.Should().NotBe("FALLBACK", "the key must be in the German catalog");
        de.Should().NotBe(en, "the German text must be translated, not copied");
        if (takesSummary)
        {
            en.Should().Contain("\"Export broken\"").And.NotContain("{summary}");
            de.Should().Contain("\"Export broken\"").And.NotContain("{summary}");
        }
    }

    /// <summary>
    /// #8978 (review): a submission with NO summary is written with the separate
    /// <c>….noSummary</c> body, which carries no placeholder. The producer must never pass an
    /// English "your feedback" as <c>{summary}</c>, which would read "hat your feedback erhalten"
    /// in German. Each no-summary body resolves in both languages, the German one is translated
    /// and says "Ihr/Ihrem Feedback" in the catalog's formal register, and no body leaves an English fragment or an
    /// unbound placeholder.
    /// </summary>
    [Theory]
    [InlineData("received")]
    [InlineData("held")]
    [InlineData("triaged")]
    [InlineData("implementing")]
    [InlineData("implemented")]
    public void FeedbackLifecycleNotice_WithoutASummary_ReadsInTheViewersLanguage(string state)
    {
        var key = $"feedback.lifecycle.notice.{state}.noSummary";
        var en = LocalizationCatalog.GetNamed(key, "en", null, fallback: "FALLBACK");
        var de = LocalizationCatalog.GetNamed(key, "de", null, fallback: "FALLBACK");

        en.Should().NotBe("FALLBACK").And.Contain("your feedback").And.NotContain("{");
        de.Should().NotBe("FALLBACK").And.NotContain("{");
        de.Should().MatchRegex("(Ihr|Ihrem) Feedback",
            "the German body names the feedback in German, in the catalog's formal register (Sie/Ihr)");
        System.Text.RegularExpressions.Regex.IsMatch(de, @"\b(dein|deinem|du)\b").Should()
            .BeFalse("the catalog addresses the reader formally");
        System.Text.RegularExpressions.Regex.IsMatch(
                LocalizationCatalog.Get("feedback.lifecycle.notice.title", "de"), @"\b(Dein|dein)\b").Should()
            .BeFalse("the notice title uses the formal register too");
        de.Should().NotContain("your feedback", "no English fragment in the German notice");
    }

    public static IEnumerable<object[]> NonDefaultLocales()
        => Locales.Supported
            .Where(l => l != Locales.Default)
            .Select(l => new object[] { l });

    /// <summary>Every shipped catalog, English included — the duplicate check applies to all.</summary>
    public static IEnumerable<object[]> AllLocales()
        => Locales.Supported.Select(l => new object[] { l });
}
