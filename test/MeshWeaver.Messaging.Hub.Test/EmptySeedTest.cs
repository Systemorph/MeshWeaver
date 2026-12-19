using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Text.RegularExpressions;
using MeshWeaver.Fixture;
using Xunit;

namespace MeshWeaver.Messaging.Hub.Test;

/// <summary>
/// 🚨 <b>An empty first value is <c>StartWithInline([])</c>, never Rx's <c>StartWith([])</c>.</b>
/// MeshWeaver#9670.
///
/// <para>Rx 7's <c>StartWith&lt;T&gt;(IObservable&lt;T&gt;, params T[] values)</c> takes the collection
/// expression <c>[]</c> as its <c>params</c> ARRAY in normal form: zero values, so the seed emits nothing and
/// a view meant to render before its provider answers waits for the provider instead. Three views of
/// <c>src/</c> carried it; <c>StartWithInline</c> takes ONE value and has no <c>params</c> form, so <c>[]</c>
/// becomes the element type's empty value and is emitted once.</para>
///
/// <para>The trap half (<see cref="Rx_StartWith_of_an_empty_collection_expression_emits_nothing"/>) is the
/// negative control: if an Rx upgrade ever changes the binding, it goes red and this guard is re-read rather
/// than trusted. <see cref="No_source_in_the_repository_writes_the_trap"/> keeps the literal out of the tree —
/// in <c>src/</c> the RS0030 ban on <c>StartWith</c> already stops it, in <c>test/</c> nothing else does.</para>
/// </summary>
public class EmptySeedTest
{
    private static ImmutableArray<T> Collect<T>(IObservable<T> source)
    {
        var seen = ImmutableArray.CreateBuilder<T>();
        using var _ = source.Subscribe(seen.Add);
        return seen.ToImmutable();
    }

    [Fact]
    public void Rx_StartWith_of_an_empty_collection_expression_emits_nothing()
    {
        // The measured trap, kept as the control: `[]` IS the params array.
        Collect(Observable.Never<string[]>().StartWith([])).Should().BeEmpty();
        Collect(Observable.Never<IReadOnlyList<int>>().StartWith([])).Should().BeEmpty();
    }

    [Fact]
    public void StartWithInline_of_an_empty_collection_expression_emits_one_empty_value()
    {
        Collect(Observable.Never<string[]>().StartWithInline([]))
            .Should().ContainSingle().Which.Should().BeEmpty();
        Collect(Observable.Never<IReadOnlyList<int>>().StartWithInline([]))
            .Should().ContainSingle().Which.Should().BeEmpty();
        Collect(Observable.Never<IReadOnlyCollection<string>>().StartWithInline([]))
            .Should().ContainSingle().Which.Should().BeEmpty();
    }

    // `.StartWith(` + optional whitespace + `[` + optional whitespace + `]` + `)` — the literal trap. The
    // `<T>`-qualified call is caught as well; `StartWithInline` is not matched.
    private static readonly Regex Trap = new(@"\.StartWith(?:<[^>()]*>)?\(\s*\[\s*\]\s*\)", RegexOptions.Compiled);

    [Fact]
    public void The_trap_pattern_matches_the_shapes_it_must_and_nothing_else()
    {
        Trap.IsMatch("x.StartWith([])").Should().BeTrue();
        Trap.IsMatch("x.StartWith( [ ] )").Should().BeTrue();
        Trap.IsMatch("x.StartWith<string[]>([])").Should().BeTrue();
        Trap.IsMatch("x.StartWithInline([])").Should().BeFalse();
        Trap.IsMatch("x.StartWith([1])").Should().BeFalse();
        Trap.IsMatch("x.StartWith(Array.Empty<int>())").Should().BeFalse();
    }

    [Fact]
    public void No_source_in_the_repository_writes_the_trap()
    {
        var self = Path.GetFullPath(RepoPaths.Combine("test", "MeshWeaver.Messaging.Hub.Test", nameof(EmptySeedTest) + ".cs"));
        var roots = new[] { "src", "test" }.Select(d => RepoPaths.Combine(d)).ToList();
        roots.Should().OnlyContain(d => Directory.Exists(d), "a guard that scans no tree passes vacuously");
        var files = roots
            .SelectMany(d => Directory.EnumerateFiles(d, "*.cs", SearchOption.AllDirectories))
            .ToList();
        files.Count.Should().BeGreaterThan(1000, "the scan must actually read the repository's sources");
        var hits = files
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !string.Equals(Path.GetFullPath(f), self, StringComparison.Ordinal))
            .SelectMany(f => File.ReadLines(f)
                .Select((line, i) => (f, i, line))
                .Where(x => !x.line.TrimStart().StartsWith("//", StringComparison.Ordinal) && Trap.IsMatch(x.line))
                .Select(x => $"{Path.GetRelativePath(RepoPaths.Combine(), x.f)}:{x.i + 1}"))
            .ToList();

        hits.Should().BeEmpty(
            "`.StartWith([])` emits NOTHING on Rx 7 — seed an empty value with `.StartWithInline([])` (MeshWeaver#9670)");
    }
}
