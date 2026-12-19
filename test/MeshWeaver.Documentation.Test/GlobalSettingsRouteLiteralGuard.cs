using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;
using MeshWeaver.Fixture;

namespace MeshWeaver.Documentation.Test;

/// <summary>
/// Governance guard: no source file may hand-write a <c>/_settings…</c> URL. The global settings
/// page is registered at <c>_Setting</c> (singular, capital S —
/// <c>GlobalSettingsNodeType.SettingsPath</c>), so every <c>/_settings/…</c> literal is a link to a
/// path that does not exist and answers <i>"does not match any registered address pattern"</i>.
///
/// <para>This is not style policing — it is the exact defect of #1817, and the reason it needs a
/// guard rather than a one-time fix is that it PROPAGATED: the About page and What's New were
/// unreachable from the profile menu for months, #1791 then copied the literal into the build chip,
/// and the profile menu's bare Settings fallback carried a fourth copy nobody had noticed (the issue
/// reports three sites; there were four). A fifth is one keystroke away, and nothing else fails when
/// it happens: the page renders "Page not found" and no test, build or log names the cause.</para>
///
/// <para>The needle is deliberately CASE-SENSITIVE and requires the leading slash, which makes it
/// exact rather than approximate:</para>
/// <list type="bullet">
///   <item><c>"_settings"</c> WITHOUT a slash is a legitimate reserved satellite/schema segment in
///     the cross-schema Postgres/Snowflake routing (<c>PostgreSqlCrossSchemaQueryProvider</c>,
///     <c>SearchableSchemasUpdater</c>) — an unrelated meaning, and untouched by this guard.</item>
///   <item><c>/_Settings</c> (capital S, plural) is the per-user notification-settings satellite
///     (<c>NotificationSettingsPaths.SettingsSegment</c>) — a real path, and untouched too.</item>
/// </list>
///
/// <para>The fix for a failure here is never to suppress it, and never to re-spell the literal
/// correctly by hand: build the link from <c>GlobalSettingsNodeType.SettingsHref</c> /
/// <c>GlobalSettingsNodeType.TabHref(tabId)</c>, which derive it from the registered path.</para>
/// </summary>
public class GlobalSettingsRouteLiteralGuard
{
    /// <summary>Repo-root directories that hold hand-authored source and mesh node content. Each
    /// MUST exist (#8954): a top-level <c>content</c> root listed here after the folder was gone was
    /// filtered out in silence, so the guard reported green over a tree it never read. Mesh node
    /// content of the platform lives under <c>src/*/Data</c> now, which <c>src</c> covers.</summary>
    internal static readonly string[] ScannedRoots =
        ["src", "test", "samples", "clients"];

    /// <summary>Repo-root directories that USED to hold authored content and were retired (#8954). One
    /// that is re-created would sit outside <see cref="ScannedRoots"/> in silence, so it is NAMED and
    /// fails: list it in <see cref="ScannedRoots"/> again, or move its content under <c>src/*/Data</c>.</summary>
    internal static readonly string[] RetiredRoots = ["content"];

    /// <summary>Extensions a human authors a navigation target in. An allow-list, as in the NUL guard.</summary>
    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".razor", ".cshtml", ".ts", ".tsx", ".js", ".jsx", ".html", ".md", ".json"
    };

    private static readonly string[] ExcludedSegments =
        ["bin", "obj", "node_modules", "TestResults", ".git", ".vs", "dist"];

    /// <summary>
    /// Assembled from parts so this file can name the offending shape without tripping its own scan
    /// (the same trick <c>NoLiteralNulInSourceGuard</c> uses for the NUL character).
    /// </summary>
    private static string Needle => "/_" + "settings";

    [Fact]
    public void NoSourceFileHandWritesTheUnregisteredSettingsRoute()
    {
        var root = RepoPaths.Root;
        var self = typeof(GlobalSettingsRouteLiteralGuard).Name + ".cs";

        var missing = MissingRoots(root);
        Assert.True(missing.Count == 0,
            $"Scanned root(s) [{string.Join(", ", missing)}] do not exist under {root}. A root that is "
            + "skipped in silence reports green over a tree nobody read (#8954): repoint or drop it.");

        var recreated = RecreatedRoots(root);
        Assert.True(recreated.Count == 0,
            $"Retired root(s) [{string.Join(", ", recreated)}] exist again under {root} and are not scanned (#8954): "
            + "add them back to ScannedRoots, or move their content under src/*/Data.");

        var offenders = ScannedRoots
            .Select(r => Path.Combine(root, r))
            .SelectMany(dir => Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            .Where(f => TextExtensions.Contains(Path.GetExtension(f)))
            .Where(f => !IsExcluded(root, f))
            .Where(f => !string.Equals(Path.GetFileName(f), self, StringComparison.Ordinal))
            .SelectMany(f => Hits(root, f))
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();

        Assert.True(offenders.Count == 0,
            $"A '{Needle}' URL is hand-written in source. The global settings node is registered at "
            + "'_Setting' (GlobalSettingsNodeType.SettingsPath), so this link 404s with \"does not "
            + "match any registered address pattern\" — that is #1817, which reached four call "
            + "sites because each one copied the literal. Build the link from "
            + "GlobalSettingsNodeType.SettingsHref / .TabHref(tabId) instead. Offending lines:\n"
            + string.Join("\n", offenders));
    }

    /// <summary>The <see cref="ScannedRoots"/> that are not directories under <paramref name="root"/>.</summary>
    internal static IReadOnlyList<string> MissingRoots(string root, IEnumerable<string>? roots = null)
        => (roots ?? ScannedRoots).Where(r => !Directory.Exists(Path.Combine(root, r))).ToList();

    /// <summary>The <see cref="RetiredRoots"/> that exist again under <paramref name="root"/> and are not scanned.</summary>
    internal static IReadOnlyList<string> RecreatedRoots(string root, IEnumerable<string>? retired = null)
        => (retired ?? RetiredRoots)
            .Where(r => !ScannedRoots.Contains(r, StringComparer.Ordinal))
            .Where(r => Directory.Exists(Path.Combine(root, r)))
            .ToList();

    /// <summary>#8954, the inverse half: a retired root that is re-created is NAMED, never left unscanned.
    /// The control is a root that exists and is not scanned (<c>.github</c>), which the check names.</summary>
    [Fact]
    public void ARecreatedRetiredRoot_IsNamed_NotLeftUnscanned()
    {
        var root = RepoPaths.Root;
        RecreatedRoots(root).Should().BeEmpty("no retired root exists again");
        RecreatedRoots(root, [.. RetiredRoots, ".github"]).Should().Equal([".github"],
            "the control: an existing, unscanned root is reported");
        RecreatedRoots(root, ["src"]).Should().BeEmpty("a root that IS scanned is never reported");
    }

    /// <summary>The negative control for #8954: a root that is not there is NAMED, never filtered.</summary>
    [Fact]
    public void AMissingScannedRoot_IsNamed_NotSkipped()
    {
        var root = RepoPaths.Root;
        MissingRoots(root, [.. ScannedRoots, "content"]).Should().Equal(["content"],
            "the retired top-level 'content' root must be reported, not silently filtered");
        MissingRoots(root).Should().BeEmpty("every root the guard scans exists");
    }

    /// <summary>Every <c>root</c>-relative <c>file:line</c> in <paramref name="path"/> holding the needle.</summary>
    private static IEnumerable<string> Hits(string root, string path)
    {
        string[] lines;
        try
        {
            lines = File.ReadAllLines(path);
        }
        catch (IOException)
        {
            yield break; // a file being written by a concurrent build is not evidence of anything
        }

        for (var i = 0; i < lines.Length; i++)
            if (lines[i].Contains(Needle, StringComparison.Ordinal))
                yield return $"  {Path.GetRelativePath(root, path)}:{i + 1}: {lines[i].Trim()}";
    }

    private static bool IsExcluded(string root, string path) =>
        Path.GetRelativePath(root, path)
            .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(segment => ExcludedSegments.Contains(segment, StringComparer.OrdinalIgnoreCase));

}
