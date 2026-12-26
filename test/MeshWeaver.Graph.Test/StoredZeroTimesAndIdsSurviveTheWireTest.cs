using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// The rule <see cref="DeclaredDefaultsSurviveTheWireTest"/> pins for numbers, switches and strings,
/// type by type for durations, dates and ids, with their nullable forms and enums beside them: a
/// stored zero never comes back as the value the member is initialized to.
/// </summary>
public class StoredZeroTimesAndIdsSurviveTheWireTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    /// <summary>An enum with a member for 0.</summary>
    public enum Level
    {
        /// <summary>The zero member.</summary>
        None,
        /// <summary>The declared default below.</summary>
        High,
    }

    /// <summary>An enum without a member for 0.</summary>
    public enum FromOne
    {
        /// <summary>The first member.</summary>
        One = 1,
    }

    private static readonly DateTime Day = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    private static readonly Guid SomeId = new("11111111-2222-3333-4444-555555555555");

    /// <summary>One member per type, each initialized to something other than its zero.</summary>
    public sealed record Declared
    {
        /// <summary>A duration.</summary>
        public TimeSpan Span { get; init; } = TimeSpan.FromMinutes(5);
        /// <summary>A date and time.</summary>
        public DateTime Moment { get; init; } = Day;
        /// <summary>A date and time with its offset.</summary>
        public DateTimeOffset Instant { get; init; } = Day;
        /// <summary>A date.</summary>
        public DateOnly Date { get; init; } = DateOnly.FromDateTime(Day);
        /// <summary>A time of day.</summary>
        public TimeOnly Time { get; init; } = TimeOnly.FromDateTime(Day);
        /// <summary>An id.</summary>
        public Guid Id { get; init; } = SomeId;
        /// <summary>An enum.</summary>
        public Level Level { get; init; } = Level.High;
        /// <summary>An enum that has no member for 0.</summary>
        public FromOne FromOne { get; init; } = FromOne.One;
        /// <summary>An optional duration.</summary>
        public TimeSpan? SpanOrNull { get; init; } = TimeSpan.FromMinutes(5);
        /// <summary>An optional date and time.</summary>
        public DateTime? MomentOrNull { get; init; } = Day;
        /// <summary>An optional date and time with its offset.</summary>
        public DateTimeOffset? InstantOrNull { get; init; } = Day;
        /// <summary>An optional date.</summary>
        public DateOnly? DateOrNull { get; init; } = DateOnly.FromDateTime(Day);
        /// <summary>An optional time of day.</summary>
        public TimeOnly? TimeOrNull { get; init; } = TimeOnly.FromDateTime(Day);
        /// <summary>An optional id.</summary>
        public Guid? IdOrNull { get; init; } = SomeId;
        /// <summary>An optional enum.</summary>
        public Level? LevelOrNull { get; init; } = Level.High;
        /// <summary>An optional number.</summary>
        public int? CountOrNull { get; init; } = 7;
        /// <summary>An optional switch.</summary>
        public bool? FlagOrNull { get; init; } = true;
    }

    /// <summary>The same types without an initializer, and as constructor parameters whose default is zero.</summary>
    public sealed record Undeclared(
        TimeSpan SpanArgument = default, DateTimeOffset InstantArgument = default, Guid IdArgument = default,
        Guid? IdOrNullArgument = null)
    {
        /// <summary>A duration.</summary>
        public TimeSpan Span { get; init; }
        /// <summary>A date and time.</summary>
        public DateTime Moment { get; init; }
        /// <summary>A date and time with its offset.</summary>
        public DateTimeOffset Instant { get; init; }
        /// <summary>A date.</summary>
        public DateOnly Date { get; init; }
        /// <summary>A time of day.</summary>
        public TimeOnly Time { get; init; }
        /// <summary>An id.</summary>
        public Guid Id { get; init; }
        /// <summary>An optional duration.</summary>
        public TimeSpan? SpanOrNull { get; init; }
    }

    private static readonly Declared Zeros = new()
    {
        Span = default, Moment = default, Instant = default, Date = default, Time = default, Id = default,
        Level = default, FromOne = default,
        SpanOrNull = default(TimeSpan), MomentOrNull = default(DateTime), InstantOrNull = default(DateTimeOffset),
        DateOrNull = default(DateOnly), TimeOrNull = default(TimeOnly), IdOrNull = default(Guid),
        LevelOrNull = default(Level), CountOrNull = 0, FlagOrNull = false,
    };

    private static readonly Declared Nulls = new()
    {
        SpanOrNull = null, MomentOrNull = null, InstantOrNull = null, DateOrNull = null, TimeOrNull = null,
        IdOrNull = null, LevelOrNull = null, CountOrNull = null, FlagOrNull = null,
    };

    /// <summary>Every member of <see cref="Declared"/>.</summary>
    public static IEnumerable<TheoryDataRow<string>> Members() =>
        typeof(Declared).GetProperties().Select(p => new TheoryDataRow<string>(p.Name));

    /// <summary>The optional members of <see cref="Declared"/>.</summary>
    public static IEnumerable<TheoryDataRow<string>> OptionalMembers() =>
        typeof(Declared).GetProperties().Where(p => Nullable.GetUnderlyingType(p.PropertyType) is not null)
            .Select(p => new TheoryDataRow<string>(p.Name));

    /// <summary>A stored zero reads back as zero, in the optional form too.</summary>
    [Theory, MemberData(nameof(Members))]
    public void AStoredZeroReadsBackAsZero(string member) => ReadsBack(Zeros, member);

    /// <summary>A stored null reads back as null.</summary>
    [Theory, MemberData(nameof(OptionalMembers))]
    public void AStoredNullReadsBackAsNull(string member) => ReadsBack(Nulls, member);

    /// <summary>JSON without the member still reads as the declared value: content written by an
    /// older build keeps its meaning.</summary>
    [Fact]
    public void AnAbsentMemberReadsAsItsDeclaredValue()
        => JsonSerializer.Deserialize<Declared>("{}", Mesh.JsonSerializerOptions).Should().Be(new Declared());

    /// <summary>Members nobody initialized are still left out of the JSON at zero.</summary>
    [Fact]
    public void AZeroNobodyDeclaredOtherwiseStaysOmitted()
    {
        var options = Mesh.JsonSerializerOptions;
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new Undeclared(), options));
        json.RootElement.EnumerateObject().Select(p => p.Name).Where(n => n != "$type").ToImmutableList()
            .Should().BeEmpty();
        JsonSerializer.Deserialize<Undeclared>(json.RootElement.GetRawText(), options).Should().Be(new Undeclared());
    }

    /// <summary>The JSON is one a serializer without the rule reads the same way.</summary>
    [Fact]
    public void AReaderWithoutTheRuleReadsTheSameValues()
    {
        var older = new JsonSerializerOptions(Mesh.JsonSerializerOptions)
        {
            TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
        };
        JsonSerializer.Deserialize<Declared>(JsonSerializer.Serialize(Zeros, Mesh.JsonSerializerOptions), older)
            .Should().Be(Zeros);
    }

    private void ReadsBack(Declared stored, string member)
    {
        var json = JsonSerializer.Serialize(stored, Mesh.JsonSerializerOptions);
        var read = JsonSerializer.Deserialize<Declared>(json, Mesh.JsonSerializerOptions);
        var property = typeof(Declared).GetProperty(member)!;
        property.GetValue(read).Should().Be(property.GetValue(stored), $"{member} was stored in {json}");
    }
}
