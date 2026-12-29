using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using MeshWeaver.Mesh.Security;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// The comparison behind the count of repeated permission snapshots (MeshWeaver#5388). A property it does
/// not compare would make a real change count as a repeat, so every property of every record is tried.
/// </summary>
public class PermissionInputDataTest
{
    public static TheoryData<Type> Records =>
        [typeof(AccessAssignment), typeof(GroupMembership), typeof(Role), typeof(PartitionAccessPolicy)];

    [Theory]
    [MemberData(nameof(Records))]
    public void EveryProperty_IsCompared(Type record)
    {
        Filled(record).HasSameDataAs(Filled(record)).Should().BeTrue("both hold the same data in lists of their own");

        var settable = record.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite).ToArray();
        settable.Should().NotBeEmpty();
        foreach (var property in settable)
        {
            var changed = Filled(record);
            property.SetValue(changed, Value(property.PropertyType, "other", false, 0));
            Filled(record).HasSameDataAs(changed).Should().BeFalse($"{record.Name}.{property.Name} differs");
        }
    }

    [Fact]
    public void AMissingContent_IsTheSameOnlyAsAMissingOne()
    {
        ((object?)null).HasSameDataAs(null).Should().BeTrue();
        ((object?)null).HasSameDataAs(new AccessAssignment()).Should().BeFalse();
        new AccessAssignment().HasSameDataAs(null).Should().BeFalse();
        new AccessAssignment().HasSameDataAs(new GroupMembership()).Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(Records))]
    public void Comparing_AllocatesNothing(Type record)
    {
        var (held, next) = (Filled(record), Filled(record));
        for (var i = 0; i < 1_000; i++)
            held.HasSameDataAs(next);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1_000; i++)
            held.HasSameDataAs(next);
        (GC.GetAllocatedBytesForCurrentThread() - before).Should().Be(0);
    }

    private static object Filled(Type record)
    {
        var filled = JsonSerializer.Deserialize(record == typeof(Role) ? "{\"Id\":\"x\"}" : "{}", record)
            ?? throw new InvalidOperationException($"{record.Name} could not be created");
        foreach (var property in record.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite))
            property.SetValue(filled, Value(property.PropertyType, "one", true, 1));
        return filled;
    }

    // Throws for a kind of property it does not know, so a new kind cannot pass untested.
    private static object Value(Type type, string text, bool flag, int number) =>
        (Nullable.GetUnderlyingType(type) ?? type) switch
        {
            var t when t == typeof(string) => text,
            var t when t == typeof(bool) => flag,
            { IsEnum: true } t => Enum.ToObject(t, number),
            var t when t == typeof(string[]) => new[] { text },
            var t when t == typeof(ImmutableList<string>) => ImmutableList.Create(text),
            var t when t == typeof(IReadOnlyList<RoleAssignment>) => new List<RoleAssignment> { new() { Role = text } },
            var t when t == typeof(IReadOnlyList<MembershipEntry>) => new List<MembershipEntry> { new() { Group = text } },
            var t => throw new NotSupportedException($"add a value for {t}")
        };
}
