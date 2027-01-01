using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;
using MeshWeaver.Fixture;

namespace MeshWeaver.Documentation.Test;

/// <summary>
/// 🚨 <b>A read of <c>commits/&lt;sha&gt;/check-runs</c> must name the check it wants
/// (<c>check_name=</c>), never filter one PAGE of them client-side</b> (#4526).
///
/// <para><b>What went wrong.</b> CD's <c>gate</c> decides which commit to deliver by asking whether
/// <c>Consolidate test results</c> — this repository's one required check — is green on it. It read
/// <c>commits/$sha/check-runs?per_page=100</c> and picked the check out of the answer with
/// <c>jq</c>. That endpoint PAGES at 100, and a main commit here collects far more than 100
/// check-runs: every workflow, every matrix leg, both synthetic probes, the combo verdict, the
/// alert jobs. Measured 2026-09-17 on <c>be8f452c79</c>, main's tip: <b>278</b> check-runs, of which
/// page 1 held <b>zero</b> named <c>Consolidate test results</c> and page 3 held its two, both
/// <c>completed/success</c> since 22:41Z the previous evening.</para>
///
/// <para><b>What it cost.</b> The gate logged <c>candidate be8f452 → absent/none</c> and walked back
/// to the tip's PARENT, saying "the tip ships on a later tick" — which never came, because the
/// truncation does not heal: a busy commit only accumulates more check-runs. Six hours of hourly
/// reconciles targeted the parent, spent its 3-attempt heal budget, and CD then reported delivery
/// STUCK with main green and ten merges unpublished.</para>
///
/// <para><b>Why a text guard.</b> The defect is invisible to every other instrument: the API answers
/// 200, the jq filter is correct, the read simply cannot see the row it is filtering for. Nothing
/// in an assembly models it, and a run only shows it once a commit crosses 100 check-runs — which
/// is a property of the repository's check volume, not of the change under test. A bigger
/// <c>per_page</c> is not the fix (100 is the maximum); asking the API for the check by name is.</para>
///
/// <para><b>And for CD even the name is not enough</b> (#10511). The same endpoint covers only the 1,000 most
/// recent check SUITES of a commit, and every scheduled run adds one to main's tip. Measured 2027-01-01: 1,248
/// suites on a tip that had been the tip for 43 hours, its check green, the named read empty. So
/// <c>main-cd.yml</c> never reads this endpoint; it asks <c>cd-target.py</c>, which reads the check through
/// the Build-and-Test run's own suite.</para>
/// </summary>
public class CheckRunReadsAreServerFilteredGuard
{
    /// <summary>
    /// Every <c>check-runs</c> read in a workflow names the check it wants, so the row it needs
    /// cannot be truncated away.
    ///
    /// <para>🚨 <c>--paginate</c> is deliberately NOT accepted as an alternative. The flag on the
    /// command line says pages were requested, not that they were CONSUMED: <c>gh api --paginate
    /// --jq …</c> emits one filtered result per page, and the surrounding <c>read -r a b</c> or
    /// <c>x=$(…)</c> still takes the first line — which is the same truncation wearing a safer
    /// spelling. A reader that genuinely wants every check-run has to aggregate the pages itself,
    /// and should say so by changing this guard deliberately rather than by matching a token.</para>
    /// </summary>
    [Fact]
    public void EveryCheckRunReadNamesTheCheck()
    {
        var offenders = CheckRunReads()
            .Where(r => !r.Url.Contains("check_name=", StringComparison.Ordinal))
            .ToList();

        Assert.True(offenders.Count == 0,
            "a workflow reads commits/<sha>/check-runs without naming the check:\n  "
            + string.Join("\n  ", offenders.Select(o => $"{o.File}:{o.Line}: {o.Url}"))
            + "\nThat endpoint pages at 100 and a main commit here carries ~280 check-runs, so the "
            + "row the reader filters for in jq may not be on the page at all — measured on "
            + "be8f452c79, where `Consolidate test results` sat on page 3 and CD read `absent/none` "
            + "for a green commit and stopped delivering (#4526). Add "
            + "`&check_name=<the check>` so the API does the filtering. If a reader genuinely needs "
            + "EVERY check-run, it must page AND aggregate them — `--paginate` alone does not do "
            + "that when the caller reads one line — so change this guard with that reader, not "
            + "around it.");
    }

    /// <summary>
    /// CD reads its required check through the one reader that a quiet tip cannot blind, at all three places
    /// that decide on it (the walk, the gate, the handoff), and never through the commit's own listing.
    /// </summary>
    [Fact]
    public void DeliveryReadsItsRequiredCheckThroughTheWorkflowRun()
    {
        var direct = CheckRunReads().Where(r => r.File == "main-cd.yml").ToList();
        Assert.True(direct.Count == 0,
            "main-cd.yml reads commits/<sha>/check-runs:\n  "
            + string.Join("\n  ", direct.Select(o => $"{o.File}:{o.Line}: {o.Url}"))
            + "\nThat listing covers only the 1,000 most recent check suites of a commit, so on a tip that stays the "
            + "tip for about a day and a half a green check reads as absent (#10511). Ask "
            + "`cd-target.py --check <sha>` instead.");

        var code = File.ReadAllLines(Path.Combine(RepoPaths.Root, ".github", "workflows", "main-cd.yml"))
            .Where(l => !Regex.IsMatch(l, @"^\s*#")).ToList();
        Assert.Equal(1, code.Count(l => l.Contains("cd-target.py --line", StringComparison.Ordinal)));
        Assert.Equal(2, code.Count(l => l.Contains("cd-target.py --check", StringComparison.Ordinal)));
    }

    /// <summary>
    /// 🚨 The matcher still recognises a read. No workflow makes one today, so without this the assertions
    /// above could pass because the pattern matches nothing at all. The first line is the read CD made until #10511.
    /// </summary>
    [Theory]
    [InlineData("""          read -r s c < <(gh api "repos/$REPO/commits/$SHA/check-runs?per_page=100&check_name=x" \""", "commits/$SHA/check-runs?per_page=100&check_name=x")]
    [InlineData("""          gh api "repos/$REPO/commits/$SHA/check-runs?per_page=100" """, "commits/$SHA/check-runs?per_page=100")]
    [InlineData("""          # gh api "repos/$REPO/commits/$SHA/check-runs" """, null)]
    [InlineData("""          gh api "repos/$REPO/check-suites/1/check-runs" """, null)]
    public void TheMatcherRecognisesARead(string line, string? url) => Assert.Equal(url, ReadIn(line));

    private sealed record Read(string File, int Line, string Url);

    /// <summary>
    /// Every <c>commits/&lt;sha&gt;/check-runs…</c> URL in <c>.github/workflows</c>, with the line
    /// it sits on. BOTH workflow extensions are read — GitHub accepts <c>.yml</c> and <c>.yaml</c>,
    /// and a guard that knows only one lets a rename walk past it. Comment lines are skipped: a
    /// comment quoting the bad shape is documentation, not a read.
    /// </summary>
    private static IReadOnlyList<Read> CheckRunReads()
    {
        var root = Path.Combine(RepoPaths.Root, ".github", "workflows");
        var reads = new List<Read>();

        var files = Directory.EnumerateFiles(root, "*.yml", SearchOption.TopDirectoryOnly)
            .Concat(Directory.EnumerateFiles(root, "*.yaml", SearchOption.TopDirectoryOnly))
            .OrderBy(f => f, StringComparer.Ordinal);

        foreach (var file in files)
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (ReadIn(lines[i]) is { } url)
                    reads.Add(new Read(Path.GetFileName(file), i + 1, url));
            }
        }

        return reads;
    }

    private static string? ReadIn(string line)
    {
        if (Regex.IsMatch(line, @"^\s*#")) return null;
        var m = Regex.Match(line, @"commits/[^""'\s]*/check-runs[^""'\s]*");
        return m.Success ? m.Value : null;
    }
}
