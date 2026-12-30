using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using MeshWeaver.Domain;
using MeshWeaver.Fixture;
using Xunit;

namespace MeshWeaver.Layout.Test;

/// <summary>
/// Which lists the node form edits as rows of fields (MeshWeaver#9585). A row that silently left a
/// member out would look complete, so one member no field can hold keeps the whole list read-only.
/// </summary>
public class RecordListMembersTest
{
    private enum Role { Author, Reviewer }

    private record Simple(string Name, string? Handle, int Count, double? Share, bool Active, DateTime? Since, Role Role);

    private record WithList(string Name, ImmutableList<string> Tags);

    private record WithRecord(string Name, Simple Nested);

    private record WithFile
    {
        public string? Name { get; init; }

        [ContentItem] public string? File { get; init; }
    }

    private record Holder
    {
        public IReadOnlyList<Simple>? ReadOnly { get; init; }
        public ImmutableList<Simple>? Immutable { get; init; }
        public Simple[]? Array { get; init; }
        public ImmutableList<WithList>? Lists { get; init; }
        public ImmutableList<WithRecord>? Records { get; init; }
        public ImmutableList<WithFile>? Files { get; init; }
        public ImmutableList<string>? Strings { get; init; }
        public string? Text { get; init; }
        public ImmutableDictionary<string, Simple>? Map { get; init; }
    }

    [Theory]
    [InlineData(nameof(Holder.ReadOnly))]
    [InlineData(nameof(Holder.Immutable))]
    [InlineData(nameof(Holder.Array))]
    public void AListOfRecordsWithSimpleMembers_ShowsEveryMember(string property)
        => Members(property).Should().Equal("Name", "Handle", "Count", "Share", "Active", "Since", "Role");

    [Theory]
    [InlineData(nameof(Holder.Lists))]
    [InlineData(nameof(Holder.Records))]
    [InlineData(nameof(Holder.Files))]
    [InlineData(nameof(Holder.Strings))]
    [InlineData(nameof(Holder.Text))]
    [InlineData(nameof(Holder.Map))]
    public void EverythingElse_StaysReadOnly(string property) => Members(property).Should().BeNull();

    private static string[]? Members(string property)
    {
        var info = typeof(Holder).GetProperty(property) ?? throw new InvalidOperationException(property);
        return EditorExtensions.RecordListMembers(info)?.Members.Select(m => m.Name).ToArray();
    }
}
