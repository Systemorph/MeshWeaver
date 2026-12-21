using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using MeshWeaver.Hosting.AspNetCore.Portal;
using MeshWeaver.Mesh;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// The user directory's email direction is DERIVED from the per-account record
/// (<see cref="UserEmailIndex"/>): an address an account no longer carries stops resolving to it,
/// removing one holder of a shared address keeps the other, and an address carried by more than one
/// account resolves to nobody (<see cref="UserIdentityLookup.Ambiguous"/>) instead of to whichever
/// node was read last.
/// </summary>
public class AnAddressResolvesToAtMostOneAccountTest
{
    private static MeshNode User(string id) => new(id) { NodeType = "User" };

    [Fact]
    public void AnAddressChangeStopsTheOldAddressResolving()
    {
        var index = new UserEmailIndex();
        var alice = User("alice");
        index.Upsert(alice, "old@example.com");

        index.Upsert(alice, "new@example.com");

        index.Resolve("old@example.com").Should().BeEmpty("the account no longer carries the old address");
        index.Resolve("new@example.com").Select(n => n.Id).Should().Equal("alice");
        index.EmailOf("alice").Should().Be("new@example.com");
    }

    [Fact]
    public void ClearingTheAddressStopsItResolving()
    {
        var index = new UserEmailIndex();
        var alice = User("alice");
        index.Upsert(alice, "a@example.com");

        index.Upsert(alice, null);

        index.Resolve("a@example.com").Should().BeEmpty();
        index.EmailOf("alice").Should().BeNull();
    }

    [Fact]
    public void TwoAccountsOnOneAddressResolveToBoth_CaseInsensitive()
    {
        var index = new UserEmailIndex();
        index.Upsert(User("alice"), "shared@example.com");
        index.Upsert(User("bob"), "Shared@Example.COM");

        index.Resolve("SHARED@example.com").Select(n => n.Id).OrderBy(id => id, StringComparer.Ordinal).Should().Equal("alice", "bob");
    }

    [Fact]
    public void RemovingOneHolderKeepsTheOther()
    {
        var index = new UserEmailIndex();
        var alice = User("alice");
        index.Upsert(alice, "shared@example.com");
        index.Upsert(User("bob"), "shared@example.com");

        index.Remove(alice);

        index.Resolve("shared@example.com").Select(n => n.Id).Should().Equal("bob");
    }

    [Fact]
    public void ReUpsertingTheSameAccountDoesNotMakeItAmbiguous()
    {
        var index = new UserEmailIndex();
        index.Upsert(User("alice"), "a@example.com");
        index.Upsert(User("ALICE"), "A@example.com");

        index.Resolve("a@example.com").Should().ContainSingle();
    }

    [Fact]
    public void ASharedAddressClassifiesAsAmbiguous_NeverFound()
    {
        var holders = System.Collections.Immutable.ImmutableArray.Create(User("alice"), User("bob"));

        foreach (var hydrated in new[] { true, false })
        {
            var lookup = UserIdentityLookup.ClassifyHolders(holders, hydrated, subscriptionFailure: null);
            lookup.IsAmbiguous.Should().BeTrue();
            lookup.Node.Should().BeNull("an address carried by two accounts resolves to nobody");
            // Shaped as Unknown for a consumer built before IsAmbiguous existed — never Unavailable,
            // whose degraded leg falls back to the address's local part.
            lookup.IsUnavailable.Should().BeFalse();
        }
    }

    [Fact]
    public void OneHolderIsFound_NoneIsUnknownOnceHydrated()
    {
        UserIdentityLookup.ClassifyHolders([User("alice")], hydrated: true, subscriptionFailure: null)
            .Node!.Id.Should().Be("alice");
        var none = UserIdentityLookup.ClassifyHolders([], hydrated: true, subscriptionFailure: null);
        none.Should().Be(UserIdentityLookup.Unknown);
        none.IsAmbiguous.Should().BeFalse();
    }

    [Fact]
    public void AmbiguousIsAVerdict_UntilDeterminedTerminatesOnIt()
    {
        var changes = new Subject<Unit>();
        var answers = new List<UserIdentityLookup>();
        using var sub = UserIdentityLookup
            .UntilDetermined(changes, () => UserIdentityLookup.Ambiguous("two accounts"))
            .Subscribe(answers.Add);

        answers.Should().ContainSingle().Which.IsAmbiguous.Should().BeTrue();
    }
}
