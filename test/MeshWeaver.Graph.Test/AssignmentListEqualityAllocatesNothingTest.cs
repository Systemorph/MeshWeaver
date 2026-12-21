using System.Text.Json;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// 🚨 <b>Comparing a scope's assignment list renders nothing</b> (core #9856/#9857, Memex #1412).
///
/// <para>The permission fold's <c>DistinctUntilChanged</c> compares a partition's whole assignment
/// list on every change to it, for every live permission subscriber. The comparer used to render each
/// assignment as a signature string into a path → string dictionary, for both lists, every time. On
/// 2026-12-21 a portal replica ran out of memory with its heap-step sampler naming exactly those
/// allocations (<c>System.String</c>, <c>Entry[String,String][]</c>,
/// <c>IListSelectIterator[RoleAssignment,String]</c>) as the leading churn at 0.7–1 GiB per second.</para>
///
/// <para>These tests pin both halves: the common case (same paths, same order) allocates nothing,
/// and the verdict is still the content-aware one the comparer exists for — a corrected grant is a
/// change, a reordered list is not.</para>
/// </summary>
public class AssignmentListEqualityAllocatesNothingTest
{
    private const int Grants = 500;

    private static readonly PermissionEvaluator.MeshNodeListPathEquality Equality =
        PermissionEvaluator.MeshNodeListPathEquality.Instance;

    private static MeshNode Typed(int i, bool denied = false) =>
        new($"user{i}_Access", "space/_Access")
        {
            Content = new AccessAssignment
            {
                AccessObject = $"user{i}",
                Roles = [new RoleAssignment { Role = "Viewer" }, new RoleAssignment { Role = "Editor", Denied = denied }],
            },
        };

    private static MeshNode Json(int i, string role = "Viewer") =>
        new($"user{i}_Access", "space/_Access")
        {
            Content = JsonDocument.Parse(
                $$"""{"$type":"AccessAssignment","accessObject":"user{{i}}","roles":[{"role":"{{role}}","denied":false}]}""")
                .RootElement.Clone(),
        };

    private static MeshNode[] List(Func<int, MeshNode> make) => Enumerable.Range(0, Grants).Select(make).ToArray();

    private static long AllocatedBy(Action action)
    {
        action();   // warm up: JIT, generic instantiation
        var before = GC.GetAllocatedBytesForCurrentThread();
        action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    [Fact]
    public void EqualTypedLists_CompareWithoutAllocating()
    {
        var a = List(i => Typed(i));
        var b = List(i => Typed(i));
        var equal = false;

        var bytes = AllocatedBy(() => equal = Equality.Equals(a, b));

        equal.Should().BeTrue();
        // The signature comparer allocated two dictionaries and ~3 strings per grant (about 650 KB here, measured).
        bytes.Should().BeLessThan(1024, $"comparing {Grants} unchanged grants must not render them; allocated {bytes} B");
    }

    [Fact]
    public void EqualJsonLists_CompareWithoutAllocating()
    {
        var a = List(i => Json(i));
        var b = List(i => Json(i));
        var equal = false;

        var bytes = AllocatedBy(() => equal = Equality.Equals(a, b));

        equal.Should().BeTrue();
        bytes.Should().BeLessThan(1024, $"comparing {Grants} unchanged JSON grants must not call GetRawText; allocated {bytes} B");
    }

    [Fact]
    public void ACorrectedTypedGrant_IsAChange()
    {
        var a = List(i => Typed(i));
        var b = List(i => Typed(i, denied: i == Grants - 1));

        Equality.Equals(a, b).Should().BeFalse();
    }

    [Fact]
    public void ACorrectedJsonGrant_IsAChange()
    {
        var a = List(i => Json(i));
        var b = List(i => Json(i, i == 7 ? "Editor" : "Viewer"));

        Equality.Equals(a, b).Should().BeFalse();
    }

    [Fact]
    public void AReorderedList_IsNotAChange()
    {
        var a = List(i => Typed(i));
        var b = a.Reverse().ToArray();

        Equality.Equals(a, b).Should().BeTrue();
    }

    [Fact]
    public void AnAddedOrRemovedGrant_IsAChange()
    {
        var a = List(i => Typed(i));

        Equality.Equals(a, a.Take(Grants - 1).ToArray()).Should().BeFalse();
        Equality.Equals(a.Take(Grants - 1).ToArray(), a).Should().BeFalse();
    }

    [Fact]
    public void TheLastOccurrenceOfAPathWins()
    {
        // A union can carry one path twice; the fold reads the last, so the comparison does too.
        var a = new[] { Typed(1, denied: true), Typed(1) };
        var b = new[] { Typed(1) };

        Equality.Equals(a, b).Should().BeTrue();
        Equality.Equals(new[] { Typed(1), Typed(1, denied: true) }, b).Should().BeFalse();
    }

    [Fact]
    public void MixedShapes_ErrTowardChanged()
    {
        var typed = new[] { Typed(1) };
        var json = new[] { Json(1) };

        Equality.Equals(typed, json).Should().BeFalse();
    }
}
