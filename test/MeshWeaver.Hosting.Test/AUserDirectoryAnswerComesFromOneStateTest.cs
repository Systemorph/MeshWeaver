using System;
using System.Collections;
using System.Collections.Generic;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reflection;
using MeshWeaver.Hosting.AspNetCore.Portal;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// "Not read yet" is never answered as "no such user" (MeshWeaver.Plugins#8305). The user directory's
/// entries and "is this directory complete?" come from ONE state, so a snapshot landing while a lookup
/// is being answered cannot pair the empty directory before it with the authority after it.
///
/// <para>The directory read is a <see cref="Subject{T}"/> the test drives, and the snapshot is released
/// at the exact instant under test — nothing here depends on timing.</para>
/// </summary>
public class AUserDirectoryAnswerComesFromOneStateTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Id = "alice";
    private const string Email = "alice@example.com";

    private readonly Subject<QueryResultChange<MeshNode>> directoryRead = new();

    private UserIdentityCache OpenDirectory()
    {
        var mesh = DispatchProxy.Create<IMeshService, DirectoryOnly>();
        ((DirectoryOnly)(object)mesh).Read = directoryRead;
        return new UserIdentityCache(mesh, Mesh, NullLogger<UserIdentityCache>.Instance);
    }

    private static string? FoundId(UserIdentityLookup lookup) => lookup.Node?.Id;

    private static MeshNode Account(string id, string email) => new(id)
    {
        NodeType = "User", State = MeshNodeState.Active, Content = new User { Email = email },
    };

    private static QueryResultChange<MeshNode> Frame(QueryChangeType type, IReadOnlyList<MeshNode> items) => new()
    {
        ChangeType = type, Items = items, Timestamp = DateTimeOffset.UtcNow,
    };

    [Fact]
    public void ASnapshotLandingDuringALookupIsNeverReadAsNoSuchUser()
    {
        using var cache = OpenDirectory();
        cache.OnDirectoryRead = () =>
        {
            cache.OnDirectoryRead = null;
            directoryRead.OnNext(Frame(QueryChangeType.Initial, [Account(Id, Email)]));
        };

        var during = cache.Lookup(Email);

        cache.Reading.Hydrated.Should().BeTrue("the snapshot landed inside the lookup");
        during.IsUnavailable.Should().BeTrue(
            "the lookup read the directory before anything had been read into it; that is 'not known "
            + "yet', and answering 'no such user' is false about a person the snapshot contains");
        FoundId(cache.Lookup(Email)).Should().Be(Id);
    }

    [Fact]
    public void ACompleteSnapshotWithoutTheAddressIsStillADefinitiveNoSuchUser()
    {
        using var cache = OpenDirectory();
        directoryRead.OnNext(Frame(QueryChangeType.Initial, [Account(Id, Email)]));

        cache.Lookup("nobody@example.com").Should().Be(UserIdentityLookup.Unknown);
    }

    [Fact]
    public void AResetBeingAppliedKeepsAnsweringFromTheStateItReplaces()
    {
        using var cache = OpenDirectory();
        directoryRead.OnNext(Frame(QueryChangeType.Initial, [Account(Id, Email)]));
        string? foundDuring = null;
        string? ownerDuring = null;

        directoryRead.OnNext(Frame(QueryChangeType.Reset, new Observed([Account(Id, "new@example.com")], () =>
        {
            foundDuring = FoundId(cache.Lookup(Email));
            ownerDuring = cache.OwnerEmailOf(Id);
        })));

        foundDuring.Should().Be(Id, "the state being replaced is complete and holds the account");
        ownerDuring.Should().Be(Email,
            "'nobody owns this id' lets a sign-in adopt it as its own partition, so it must never be "
            + "answered about a taken id because the directory is being rebuilt");
        cache.OwnerEmailOf(Id).Should().Be("new@example.com");
        cache.Lookup(Email).Should().Be(UserIdentityLookup.Unknown);
    }

    /// <summary>Rows that report, once, that they have started being read.</summary>
    private sealed class Observed(IReadOnlyList<MeshNode> rows, Action onRead) : IReadOnlyList<MeshNode>
    {
        public MeshNode this[int index] => rows[index];
        public int Count => rows.Count;
        public IEnumerator<MeshNode> GetEnumerator()
        {
            onRead();
            return rows.GetEnumerator();
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>An <see cref="IMeshService"/> that serves the directory read and nothing else.</summary>
    public class DirectoryOnly : DispatchProxy
    {
        /// <summary>The read the directory subscribes to.</summary>
        public IObservable<QueryResultChange<MeshNode>>? Read { get; set; }

        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.Name == nameof(IMeshService.Query) && targetMethod.IsGenericMethod
                ? Read
                : throw new NotSupportedException(targetMethod?.Name);
    }
}
