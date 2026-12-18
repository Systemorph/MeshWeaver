using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;
using MeshWeaver.Fixture;

namespace MeshWeaver.Documentation.Test;

/// <summary>
/// 🚨 <b>Every image in a published set must be version-tagged from the SAME source of truth</b>
/// (#2555).
///
/// <para><b>What went wrong.</b> <c>main-cd.yml</c>'s portal leg computes <c>$(Version)</c> from a
/// project in THIS repo, so it publishes <c>memex-portal-ai:3.0.0-rc8.ci.&lt;n&gt;</c>. The migration
/// leg read <c>plugins-repo/src/Memex.Database.Migration</c> — a project in <b>MeshWeaver.Plugins</b>,
/// which does not inherit this repo's root <c>Directory.Build.props</c>. It therefore evaluated to
/// the csproj's own default and published <c>memex-migration:1.0.0</c>, run after run, while a
/// comment three lines above asserted the two tags were "identical across the two legs by
/// construction".</para>
///
/// <para><b>Why it is a correctness problem.</b> <c>helm-release.yml</c> derives the migration image
/// tag from the PORTAL image's tag, on the sound reasoning that a schema migration must ride the
/// same build as the code that will run against it. With no matching version tag on
/// <c>memex-migration</c>, every <c>helm upgrade</c> minted a Job pinned to a tag that had never
/// existed. On 2026-08-27 that Job sat in <c>ImagePullBackOff</c> for 6 h 27 m — 1699 pull attempts —
/// and nothing reported it, because <c>DbVersionGate</c> only refuses to serve when
/// <c>db_version</c> is BELOW <c>DbVersion.Latest</c>. A migration that can never run is invisible
/// until the deploy that needs it.</para>
///
/// <para><b>Why a text guard.</b> The invariant lives in a workflow file and is about which
/// repository a path points into — there is no assembly to reflect over, and the failure is
/// silent by construction: both legs succeed, both push, and only the pair of tags is wrong.</para>
/// </summary>
public class CdImageVersionsShareOneSourceGuard
{
    private const string Workflow = ".github/workflows/main-cd.yml";

    /// <summary>
    /// Every <c>-getProperty:Version</c> in CD must read a project that lives in THIS repository.
    /// Any local project works — they all inherit the root <c>Directory.Build.props</c>, so they
    /// resolve one value per run — but a path into a sibling checkout resolves that repository's
    /// own scheme instead, which is exactly how the published set stopped sharing a tag.
    /// </summary>
    [Fact]
    public void EveryVersionIsComputedFromThisRepository()
    {
        var offenders = VersionSources().Where(IsForeignCheckout).ToList();

        Assert.True(offenders.Count == 0,
            "main-cd.yml computes an image version from a project outside this repository:\n  "
            + string.Join("\n  ", offenders)
            + "\nA project in another checkout does not inherit this repo's root Directory.Build.props, "
            + "so it yields a different version and the published set stops sharing one tag (#2555). "
            + "Read it from a project in this repo — the portal leg's comment says which, and why.");
    }

    /// <summary>
    /// The checkout paths CD clones sibling repositories into. Named explicitly rather than
    /// inferred from "does the file exist", because this test must fail on a workflow file it can
    /// read even when the sibling checkout is absent — which is the normal state locally, and
    /// would otherwise make the guard pass for the wrong reason.
    /// </summary>
    private static bool IsForeignCheckout(string project) =>
        project.StartsWith("plugins-repo/", StringComparison.Ordinal)
        || project.StartsWith("chart-src/", StringComparison.Ordinal)
        || project.StartsWith("/", StringComparison.Ordinal)
        || project.Contains("${{", StringComparison.Ordinal);

    /// <summary>
    /// 🚨 Discovery found something. Without this, a rename of the step or a change to the
    /// <c>-getProperty</c> spelling would empty the set and turn the assertion above green while
    /// verifying nothing — the failure mode this repo hits most often.
    /// </summary>
    [Fact]
    public void TheWorkflowActuallyYieldsVersionComputations()
    {
        var sources = VersionSources();

        Assert.True(sources.Count >= 2,
            $"Expected at least the portal and migration legs to compute a version; found {sources.Count}. "
            + "Either the steps were renamed or the matcher no longer recognises them — in both cases "
            + "this guard checks nothing.");
    }

    /// <summary>
    /// Every project path handed to <c>-getProperty:Version</c>, normalised and with any
    /// <c>${{ }}</c> expression left intact so an interpolated path is visible rather than silently
    /// rewritten into something that looks local.
    /// </summary>
    private static IReadOnlyList<string> VersionSources()
    {
        var body = File.ReadAllText(Path.Combine(RepoPaths.Root, Workflow));

        // `dotnet msbuild <project> \` … `-getProperty:Version` — the project is the first argument,
        // and the flag may sit on a continuation line, so the two are matched together.
        var matches = Regex.Matches(
            body,
            @"dotnet\s+msbuild\s+(?<project>[^\s\\]+)(?<tail>(?:[^\n]|\\\s*\n)*?-getProperty:Version)",
            RegexOptions.Singleline);

        return [.. matches.Select(m => m.Groups["project"].Value.Replace('\\', '/'))];
    }

    /// <summary>
    /// 🚨 <b>Every leg of a published set must be BUILT from the same plugin COMMIT</b> — the same
    /// rule as the version above, one level down: not "tagged from one source of truth" but
    /// "compiled from one tree".
    ///
    /// <para><b>What went wrong.</b> Each consumer resolved the plugins ref for itself.
    /// <c>gate</c> resolved the HEAD of <c>MW_PLUGINS_REF</c> (default <c>main</c>) ONCE, minted the
    /// image-set identity from it, and <c>promote</c> tagged the portal
    /// <c>&lt;core-sha&gt;-p&lt;plugins-sha&gt;</c> with that value — while <c>portal-image</c>,
    /// <c>migration-image</c> and the two reusable calls each checked out the BRANCH, seconds to
    /// minutes later. <c>node-repo-module-pack</c> alone checks the content repo out three times.
    /// A plugins merge landing mid-run therefore produced an image built from a commit the pair tag
    /// does not name, and — the part that matters — a portal image and the module bundles sealed
    /// beside it from DIFFERENT trees. There is no image that can serve a mixed set of module
    /// builds; that is the whole reason the pair key (#2622) exists.</para>
    ///
    /// <para><b>Why it is silent.</b> Every leg succeeds. Every image pushes. The tags are
    /// well-formed. Only the provenance they assert is false, and nothing compares a built tree to
    /// the sha that named it — exactly the shape of #2555 one layer up.</para>
    ///
    /// <para>Asserted structurally: every checkout or reusable call in CD that names a plugin
    /// repository must take its ref from <c>needs.gate.outputs.plugins_sha</c>, the value
    /// <c>gate</c> resolved once. A branch name there — <c>main</c>, or the steering variable
    /// unresolved — is the regression.</para>
    ///
    /// <para>🚨 <b>The one register this rule does not govern, and why it is still read here.</b>
    /// The rule's own hazard (commit ce16aa65c, 2026-09-01): <i>"A plugins merge landing mid-run
    /// therefore produces an image built from a commit the pair tag does not name — the tag
    /// asserting a provenance that was never true — and, the half that actually breaks hosts, a
    /// portal image and the module bundles sealed beside it from DIFFERENT trees. There is no image
    /// that can serve a mixed set of module builds."</i> Both halves are about SET MEMBERS: a tree
    /// whose bytes enter the image or the seal, and a tag that asserts which tree that was.</para>
    ///
    /// <para><c>satellite-compat</c> (2026-09-12) points the reusable compile gate at each
    /// satellite's <c>main</c>. Those checkouts are not members of the image set — nothing they
    /// contain is built into an image or sealed beside one, and no tag names them — so there is no
    /// provenance for a mid-run merge to falsify; a merge landing between two legs merely means two
    /// satellites were measured at their own respective tips, each of which the leg RECORDS as a sha
    /// in its verdict artifact — beside BOTH image digests it judged against, this run's and the
    /// baseline's. Pinning them to the plugins sha would be a category error (a different
    /// repository). The detector still SEES them (it must, or it is blind to a satellite
    /// that a future job promotes into a build input); what excuses them is a POSITIVE assertion
    /// in <see cref="TheSatelliteCompatRegister_IsAMeasurementNotAnImageInput"/>, not a blind spot.</para>
    /// </summary>
    [Fact]
    public void EveryPluginCheckoutUsesTheCommitTheGateResolved()
    {
        var pins = PluginRefs().Where(x => !x.InSatelliteCompat).ToList();

        // The three image legs that build the portal HOST (portal-ai, migration, control). The two
        // reusable Plugins calls that used to be counted here left with policy
        // `platform-module-deploy-separate` — the platform deploy packs and seals no module.
        Assert.True(pins.Count >= 3,
            $"Expected at least the three image legs to name a plugin "
            + $"repository in {Workflow}; found {pins.Count}. Either they were renamed or the "
            + "matcher no longer recognises them — in both cases this guard checks nothing.");

        // 🚨 EQUALITY, not Contains (Copilot, #2967). `Contains` would accept
        // `${{ needs.gate.outputs.plugins_sha || 'main' }}` — the pinned sha with the branch
        // restored as a fallback, which is the regression itself wearing the fix's name. A
        // fallback is not a safety net here: `gate` already fails RED on an unresolvable ref, so
        // the only way the sha is empty is a gate that did not run, and then the job must not run
        // either. Quoting and inner whitespace are tolerated; a second expression is not.
        var offenders = pins.Where(x => !PinnedExactly.IsMatch(x.Ref)).ToList();

        Assert.True(offenders.Count == 0,
            "main-cd.yml reaches into a plugin repository at a ref it resolved for itself:\n  "
            + string.Join("\n  ", offenders.Select(x => $"line {x.Line}: {x.Repo} @ {x.Ref}"))
            + "\nEvery leg of one run must build from ONE plugin commit — the sha `gate` already "
            + "resolved and `promote` tags the image set with. Re-resolving a branch here lets a "
            + "mid-run merge ship an image whose pair tag names a different tree, and lets the "
            + "module bundles be sealed from a third. Use ${{ needs.gate.outputs.plugins_sha }}; "
            + "MW_PLUGINS_REF keeps steering the run through `gate`, which resolves it ONCE.");
    }

    /// <summary>
    /// <b>The <c>satellite-compat</c> register is a measurement, not an image input.</b> The
    /// exemption above is only honest if what it exempts is exactly that: the satellites, at their
    /// own default branch, and never the plugin repository whose commit IS a set member. Each
    /// clause fails by name if a future edit turns the register into something else.
    /// </summary>
    [Fact]
    public void TheSatelliteCompatRegister_IsAMeasurementNotAnImageInput()
    {
        var register = PluginRefs().Where(x => x.InSatelliteCompat).ToList();

        Assert.True(register.Count >= 3,
            $"Expected the satellite-compat matrix in {Workflow} to name at least the three satellites; "
            + $"found {register.Count}. Either the job was renamed or its register moved — in both "
            + "cases the exemption in EveryPluginCheckoutUsesTheCommitTheGateResolved excuses nothing "
            + "and this guard checks nothing.");

        var plugins = register.Where(x => x.Repo.Equals("Systemorph/MeshWeaver.Plugins", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.True(plugins.Count == 0,
            "satellite-compat must never check MeshWeaver.Plugins: Plugins is BUILT in this run at "
            + "gate's plugins_sha and its modules publish on Plugins' own lane — compiling it from "
            + "a moving branch here would judge a tree the set does not contain. Found:\n  "
            + string.Join("\n  ", plugins.Select(x => $"line {x.Line}")));

        // The matrix entries carry no `ref:` of their own; the ONE ref for the whole register is the
        // reusable call's `content-ref:`, and it is a satellite BRANCH — what that satellite's daily
        // run would bake. A sha here would be one this run resolved for itself, which is precisely
        // the shape the rule above forbids for a set member; for a non-member it would merely be a
        // stale measurement wearing a pin's name. Since policy `major-lines-run-separately` the
        // branch is the delivery LINE's declared `satelliteRef` (.github/delivery-lines.json), read
        // through `gate` — so both halves are asserted: the call reads that output, and every line
        // declares a branch name there, never a sha.
        var lines = File.ReadAllLines(Path.Combine(RepoPaths.Root, Workflow));
        var (start, end) = SatelliteCompatRange(lines);
        var contentRef = lines[start..end]
            .Where(l => !Regex.IsMatch(l, @"^\s*#"))
            .Select(l => Regex.Match(l, @"^\s*content-ref:\s*(?<ref>.+?)\s*$"))
            .Where(m => m.Success)
            .Select(m => m.Groups["ref"].Value)
            .ToList();
        Assert.Equal(new[] { "${{ needs.gate.outputs.satellite_ref }}" }, contentRef);

        using var declaration = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Combine(RepoPaths.Root, ".github/delivery-lines.json")));
        var satelliteRefs = declaration.RootElement.GetProperty("lines").EnumerateArray()
            .Select(l => l.GetProperty("satelliteRef").GetString() ?? "")
            .ToList();
        Assert.NotEmpty(satelliteRefs);
        Assert.All(satelliteRefs, r => Assert.False(
            Regex.IsMatch(r, "^[0-9a-f]{7,40}$") || r.Length == 0,
            $"a delivery line declares satelliteRef '{r}' — it must be a satellite BRANCH, never a sha"));
    }

    /// <summary>The one accepted ref: the sha <c>gate</c> resolved, and nothing else beside it.</summary>
    private static readonly Regex PinnedExactly =
        new(@"^[""']?\$\{\{\s*needs\.gate\.outputs\.plugins_sha\s*\}\}[""']?$", RegexOptions.Compiled);

    /// <summary>
    /// Every place CD names a plugin repository, paired with the ref that checkout or reusable call
    /// will use — the next <c>ref:</c>/<c>content-ref:</c> within the same <c>with:</c> block.
    /// Comment lines are skipped: this workflow explains its own history in prose, and a matcher
    /// that read a comment would report an edge that does not exist.
    /// </summary>
    private static IReadOnlyList<(int Line, string Repo, string Ref, bool InSatelliteCompat)> PluginRefs()
    {
        var lines = File.ReadAllLines(Path.Combine(RepoPaths.Root, Workflow));
        var found = new List<(int, string, string, bool)>();
        var (compatStart, compatEnd) = SatelliteCompatRange(lines);

        for (var i = 0; i < lines.Length; i++)
        {
            if (Regex.IsMatch(lines[i], @"^\s*#")) continue;
            var repo = Regex.Match(lines[i], @"^\s*(?:content-)?repository:\s*(?<repo>Systemorph/MeshWeaver\.[A-Za-z.]+)\s*$");
            if (!repo.Success) continue;

            // The ref sits within the same `with:` block — a handful of lines, never a whole job.
            var refValue = "<none>";
            for (var j = i + 1; j < Math.Min(i + 8, lines.Length); j++)
            {
                if (Regex.IsMatch(lines[j], @"^\s*#")) continue;
                var m = Regex.Match(lines[j], @"^\s*(?:content-)?ref:\s*(?<ref>.+?)\s*$");
                if (m.Success) { refValue = m.Groups["ref"].Value; break; }
            }

            found.Add((i + 1, repo.Groups["repo"].Value, refValue, i >= compatStart && i < compatEnd));
        }

        return found;
    }

    /// <summary>The [start, end) line range of the <c>satellite-compat</c> job, or an empty range
    /// when the job is absent — in which case nothing is exempted and the register test above
    /// fails by name rather than this helper guessing.</summary>
    private static (int Start, int End) SatelliteCompatRange(string[] lines)
    {
        var start = Array.FindIndex(lines, l => l.Equals("  satellite-compat:", StringComparison.Ordinal));
        if (start < 0) return (0, 0);
        var end = Array.FindIndex(lines, start + 1, l =>
            l.Length > 3 && l.StartsWith("  ", StringComparison.Ordinal) && l[2] != ' ' && l[^1] == ':'
            && l[2..^1].All(c => char.IsLetterOrDigit(c) || c == '-' || c == '_'));
        return (start, end < 0 ? lines.Length : end);
    }
}
