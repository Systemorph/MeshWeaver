using System.Text.Json;
using MeshWeaver.Data.Serialization;
using Xunit;

namespace MeshWeaver.Data.Test;

/// <summary>
/// Seeded PROPERTY test for <see cref="StringDelta"/> over text that mixes ASCII, BMP characters
/// and emoji outside the BMP that share their HIGH surrogate (U+1F6A8, U+1F4B0, U+1F501, U+1F510 —
/// all <c>\uD83D…</c>) or their LOW surrogate (U+1F928 <c>🤨</c>, U+1F528
/// <c>🔨</c>). Those pairs are exactly where a code-unit prefix/suffix match ends one
/// unit INTO a character, and a splice that carries a lone surrogate is rewritten to U+FFFD by the
/// JSON writer — the stored-source corruption of MeshWeaver#9196. The seeds are fixed, so a red
/// run names a reproducible case.
/// </summary>
public class StringDeltaSurrogatePropertyTest
{
    private static readonly string[] Alphabet =
    [
        "a", "b", " ", "(", "\"", "\n",          // ASCII
        "é", "ß", "→", "中",                       // BMP, non-ASCII
        "\U0001F6A8", "\U0001F4B0", "\U0001F501", "\U0001F510", // shared high surrogate \uD83D
        "\U0001F928", "\U0001F528",               // shared low surrogate \uDD28
    ];

    private const int Iterations = 4000;

    public static TheoryData<int> Seeds => new() { 1, 7, 42, 9196, 20261114 };

    [Theory]
    [MemberData(nameof(Seeds))]
    public void Compute_RandomEdits_NeverSplitAPair_AndSurviveTheWire(int seed)
    {
        var rng = new Random(seed);
        for (var i = 0; i < Iterations; i++)
        {
            var oldValue = RandomText(rng, rng.Next(0, 12));
            var newValue = Edit(rng, oldValue);
            var d = StringDelta.Compute(oldValue, newValue);
            var label = $"seed {seed}, iteration {i}: {Escape(oldValue)} -> {Escape(newValue)} gave [{d.Start}, {d.RemovedLength}, {Escape(d.Inserted)}]";

            d.Apply(oldValue).Should().Be(newValue, label);
            IsWholeText(d.Inserted).Should().BeTrue($"the inserted span is whole text — {label}");
            IsWholeText(oldValue.Substring(0, d.Start)).Should().BeTrue($"the kept prefix is whole text — {label}");
            IsWholeText(oldValue.Substring(d.Start, d.RemovedLength)).Should().BeTrue($"the removed range cuts no pair — {label}");
            IsWholeText(oldValue.Substring(d.Start + d.RemovedLength)).Should().BeTrue($"the kept suffix is whole text — {label}");

            // The wire is where a lone surrogate becomes U+FFFD.
            var back = JsonSerializer.Deserialize<string>(JsonSerializer.Serialize(d.Inserted))
                       ?? throw new InvalidOperationException(label);
            back.Should().Be(d.Inserted, $"the JSON round trip is lossless — {label}");
            new StringDelta(d.Start, d.RemovedLength, back).Apply(oldValue).Should().Be(newValue, label);
        }
    }

    /// <summary>Two edits computed from the SAME base on disjoint halves merge to both edits, with
    /// every pair whole — the concurrent-edit path of MeshNodePatchMerge.</summary>
    [Theory]
    [MemberData(nameof(Seeds))]
    public void ApplyAll_DisjointRandomEdits_MergeWhole(int seed)
    {
        var rng = new Random(seed);
        for (var i = 0; i < Iterations; i++)
        {
            var left = RandomText(rng, rng.Next(1, 8));
            var right = RandomText(rng, rng.Next(1, 8));
            const string separator = "||||";
            var baseValue = left + separator + right;
            var leftEdited = Edit(rng, left);
            var rightEdited = Edit(rng, right);

            var a = StringDelta.Compute(baseValue, leftEdited + separator + right);
            var b = StringDelta.Compute(baseValue, left + separator + rightEdited);
            var label = $"seed {seed}, iteration {i}: {Escape(baseValue)}";
            if (StringDelta.Overlaps(a, b))
                continue; // abutting pure inserts at one point — a version conflict by design

            var merged = StringDelta.ApplyAll(baseValue, [a, b]);
            merged.Should().Be(leftEdited + separator + rightEdited, label);
            IsWholeText(merged).Should().BeTrue(label);
        }
    }

    private static string RandomText(Random rng, int characters)
    {
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < characters; i++)
            sb.Append(Alphabet[rng.Next(Alphabet.Length)]);
        return sb.ToString();
    }

    /// <summary>A random insert, delete or replace at a CHARACTER boundary (never inside a pair —
    /// the inputs are valid text; only the delta may not be).</summary>
    private static string Edit(Random rng, string value)
    {
        var bounds = Boundaries(value);
        var start = bounds[rng.Next(bounds.Count)];
        var endCandidates = bounds.Where(b => b >= start).ToList();
        var end = endCandidates[rng.Next(endCandidates.Count)];
        var inserted = rng.Next(3) == 0 ? string.Empty : RandomText(rng, rng.Next(1, 4));
        return string.Concat(value.AsSpan(0, start), inserted, value.AsSpan(end));
    }

    private static List<int> Boundaries(string s)
    {
        var result = new List<int> { 0 };
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i])) i++;
            result.Add(i + 1);
        }
        return result;
    }

    private static bool IsWholeText(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]))
            {
                if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1])) return false;
                i++;
            }
            else if (char.IsLowSurrogate(s[i]))
                return false;
        }
        return true;
    }

    private static string Escape(string s) =>
        string.Concat(s.Select(c => c < 0x80 && !char.IsControl(c) ? c.ToString() : $"\\u{(int)c:X4}"));
}
