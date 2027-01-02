using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Reflection;
using System.Text.Json;
using MeshWeaver.Hosting.Persistence;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 <b>A DECORATOR THAT DOES NOT FORWARD A DEFAULT INTERFACE MEMBER SILENTLY DISABLES IT FOR
/// EVERYTHING BELOW</b> — and nothing about the results says so.
///
/// <para><b>The shape.</b> <see cref="IStorageAdapter.ReadMany"/> has a DEFAULT implementation
/// (<c>Observable.Merge(paths.Select(Read))</c>). A decorator that declares no <c>ReadMany</c>
/// therefore does not "pass the call through" — dispatch lands on the default INSIDE that
/// decorator, which fans the batch back out into one point read per path through the decorator's
/// own <c>Read</c>. Everything below it, however correctly it batches, is unreachable. The emitted
/// nodes are identical either way; only the round-trips and the FAILURE MODES differ, so the
/// omission is invisible to every functional test of the result.</para>
///
/// <para><b>It has happened twice in this file's neighbourhood.</b>
/// <c>VersionWritingStorageAdapter</c> carries a 🚨 comment on <c>Changes</c> recording the first
/// time — a missing forward stopped every synced query from re-emitting and reddened ~25 tests. The
/// same type then did it again with <c>ReadMany</c> (#4200): it is the production chain's third
/// layer (<c>SubtreeDeletionGuard → MonotonicWriteGuard → VersionWriting → PersistenceService</c>),
/// so its single omission degraded every batched read in every deployed host — which is how a
/// half-provisioned partition came to be spelled exactly like an absent node in the boot
/// completeness sweep. A review caught the second one; this guard is so a third does not need to be
/// caught by a reviewer.</para>
///
/// <para>🚨 <b>The denominator, stated.</b> This guard checks ONE member, <c>ReadMany</c>, over the
/// DECORATOR shape — a concrete <see cref="IStorageAdapter"/> built over another one. It does NOT
/// check the other default members that carry the identical hazard: measured while writing it,
/// <c>WriteMany</c> is un-forwarded by three of these five decorators and <c>DeleteMany</c> by two.
/// Whether each of those is deliberate is a separate question from this one and is not answered
/// here. It also does not cover an adapter that REPLACES the chain rather than decorating it
/// (<c>RoutingProxyAdapter</c> takes a hub and a router, not an inner adapter) — that one carries
/// its own override, but no structural rule holds it there.</para>
/// </summary>
public class StorageAdapterDecoratorsForwardBatchReadGuard
{
    /// <summary>The member whose default silently degrades a batch when a decorator omits it.</summary>
    private const string Member = nameof(IStorageAdapter.ReadMany);

    /// <summary>
    /// The assemblies that define storage adapters: the contract (for any adapter shipped beside
    /// the interface) and the hosting assembly where the production chain lives.
    /// </summary>
    private static IEnumerable<Assembly> ScannedAssemblies =>
        [typeof(IStorageAdapter).Assembly, typeof(PersistenceService).Assembly];

    /// <summary>
    /// A DECORATOR: a concrete <see cref="IStorageAdapter"/> that is CONSTRUCTED OVER another one.
    /// That constructor parameter is exactly what makes it able to intercept — and therefore to
    /// degrade — a default member on its way down.
    /// </summary>
    private static bool IsDecorator(Type type) =>
        type is { IsAbstract: false, IsInterface: false }
        && typeof(IStorageAdapter).IsAssignableFrom(type)
        && type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Any(c => c.GetParameters().Any(p => typeof(IStorageAdapter).IsAssignableFrom(p.ParameterType)));

    /// <summary>
    /// Does <paramref name="type"/> declare the member ITSELF? Inheriting it is not forwarding:
    /// the default is precisely what must not be reached. Explicit interface implementations are
    /// non-public and name-mangled, so both spellings count.
    /// </summary>
    private static bool Declares(Type type) =>
        type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic
                        | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Any(m => m.Name == Member || m.Name.EndsWith("." + Member, StringComparison.Ordinal));

    private static List<Type> Decorators() =>
        ScannedAssemblies
            .SelectMany(a => a.GetTypes())
            .Where(IsDecorator)
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToList();

    [Fact]
    public void EveryStorageAdapterDecorator_ForwardsTheBatchedRead()
    {
        var silent = Decorators()
            .Where(t => !Declares(t))
            .Select(t => $"{t.FullName} declares no {Member}")
            .ToList();

        silent.Should().BeEmpty(
            $"a decorator that omits {Member} does not pass the call through — dispatch lands on "
            + "the interface DEFAULT inside it, the batch is fanned back into one point read per "
            + "path through that decorator's own Read, and every batched implementation below it "
            + "becomes unreachable. Nothing in the emitted nodes says so. Forward it (pure "
            + "delegation is usually the whole implementation; a scoping or remapping decorator "
            + "applies its rule to the SET first). Offenders:\n  "
            + string.Join("\n  ", silent));
    }

    /// <summary>Does <paramref name="type"/> declare the PROPERTY <paramref name="property"/> itself (either spelling)?</summary>
    private static bool DeclaresProperty(Type type, string property) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.NonPublic
                           | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Any(p => p.Name == property || p.Name.EndsWith("." + property, StringComparison.Ordinal));

    /// <summary>
    /// 🚨 The same hazard, on the feed's other half (Plugins#3000). A decorator that forwards
    /// <see cref="IStorageAdapter.Changes"/> but inherits <see cref="IStorageAdapter.ChangeFeedGaps"/>
    /// hands its consumers every notification and HIDES every declared hole in them — the default
    /// never emits — so each cache above it stays stale after a lost LISTEN window exactly as it did
    /// before the gap signal existed, with nothing in any result to say so. The rule is scoped to
    /// decorators that forward the feed at all: one that publishes no feed has no gap to hide.
    /// </summary>
    [Fact]
    public void EveryDecoratorThatForwardsTheFeed_ForwardsItsGaps()
    {
        var feedForwarders = Decorators()
            .Where(ForwardsTheFeed)
            .ToList();
        feedForwarders.Count.Should().BeGreaterThanOrEqualTo(3,
            "the production chain's SubtreeDeletionGuard, MonotonicWriteGuard and VersionWriting all "
            + "forward the feed; fewer means the predicate stopped matching and this rule is vacuous. "
            + $"Saw: {string.Join(", ", feedForwarders.Select(t => t.Name))}");

        var hiding = feedForwarders
            .Where(HidesTheGaps)
            .Select(t => $"{t.FullName} forwards Changes but declares no ChangeFeedGaps")
            .ToList();

        hiding.Should().BeEmpty(
            "a decorator that forwards the change feed must forward its declared gaps too, or every "
            + "cache above it misses the one signal that says notifications were lost. Offenders:\n  "
            + string.Join("\n  ", hiding));

        // Mutation arms, through the SAME two predicates the rule applies: a decorator that
        // forwards the feed but inherits the gap default must be flagged, one that forwards both
        // must be cleared, and one that forwards neither is out of scope.
        ForwardsTheFeed(typeof(GapHidingDouble)).Should().BeTrue("it declares Changes");
        HidesTheGaps(typeof(GapHidingDouble)).Should().BeTrue(
            "it forwards Changes and inherits ChangeFeedGaps — the omission this rule exists to catch");
        ForwardsTheFeed(typeof(GapForwardingDouble)).Should().BeTrue("it declares Changes");
        HidesTheGaps(typeof(GapForwardingDouble)).Should().BeFalse("it forwards both halves of the feed");
        ForwardsTheFeed(typeof(ForgetfulDouble)).Should().BeFalse(
            "it publishes no feed, so it has no gap to hide and is out of this rule's scope");
    }

    /// <summary>Does <paramref name="type"/> declare the METHOD <paramref name="method"/> itself (either spelling)?</summary>
    private static bool DeclaresMethod(Type type, string method) =>
        type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic
                        | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Any(m => m.Name == method || m.Name.EndsWith("." + method, StringComparison.Ordinal));

    /// <summary>
    /// The same hazard on the conditional write every node hub saves with (#9133). The default reads, compares
    /// and writes in separate steps, so a change stored in between is overwritten.
    /// </summary>
    [Fact]
    public void EveryDecoratorThatWrites_ForwardsTheConditionalWrite()
    {
        var writing = Decorators();
        writing.Count.Should().BeGreaterThanOrEqualTo(5,
            $"fewer means the predicate stopped matching. Saw: {string.Join(", ", writing.Select(t => t.Name))}");
        writing.Where(t => !DeclaresMethod(t, nameof(IStorageAdapter.WriteIfVersion))).Select(t => t.FullName)
            .Should().BeEmpty("a decorator that inherits the default makes every conditional write below it non-atomic");
        DeclaresMethod(typeof(ForgetfulDouble), nameof(IStorageAdapter.WriteIfVersion)).Should().BeFalse("CONTROL: an omission is seen");
    }

    /// <summary>
    /// 🚨 The same hazard on the compare-and-delete (#6856). A decorator that forwards the strict
    /// <see cref="IStorageAdapter.DeleteIfExists"/> but inherits
    /// <see cref="IStorageAdapter.DeleteIfVersionAtMost"/> downgrades every version-guarded delete
    /// below it to a non-atomic read-compare-delete — a newer row written between the read and the
    /// delete is removed, which is the exact defect the primitive exists to close. Scoped to the
    /// decorators that forward the strict delete at all: one that does not is non-strict already.
    /// </summary>
    [Fact]
    public void EveryDecoratorThatForwardsTheStrictDelete_ForwardsTheCompareAndDelete()
    {
        var strict = Decorators()
            .Where(t => DeclaresMethod(t, nameof(IStorageAdapter.DeleteIfExists)))
            .ToList();
        strict.Count.Should().BeGreaterThanOrEqualTo(3,
            "the production chain's SubtreeDeletionGuard, MonotonicWriteGuard and VersionWriting all "
            + "forward DeleteIfExists; fewer means the predicate stopped matching and this rule is vacuous. "
            + $"Saw: {string.Join(", ", strict.Select(t => t.Name))}");

        var downgrading = strict
            .Where(t => !DeclaresMethod(t, nameof(IStorageAdapter.DeleteIfVersionAtMost)))
            .Select(t => $"{t.FullName} forwards DeleteIfExists but declares no DeleteIfVersionAtMost")
            .ToList();
        downgrading.Should().BeEmpty(
            "a decorator that forwards the strict delete must forward the compare-and-delete too, or "
            + "every version-guarded delete below it loses its atomicity. Offenders:\n  "
            + string.Join("\n  ", downgrading));

        // Mutation arms through the same predicate: a decorator inheriting the default is flagged,
        // and one that declares it is cleared.
        DeclaresMethod(typeof(ForgetfulDouble), nameof(IStorageAdapter.DeleteIfVersionAtMost)).Should().BeFalse();
        DeclaresMethod(typeof(CompareAndDeleteForwardingDouble), nameof(IStorageAdapter.DeleteIfVersionAtMost))
            .Should().BeTrue();
    }

    /// <summary>
    /// The incarnation-aware compare-and-delete (#6856) has the same hazard one level up: a decorator
    /// that forwards <see cref="IStorageAdapter.DeleteIfVersionAtMost"/> but inherits
    /// <see cref="IStorageAdapter.DeleteIfIncarnationAtMost"/> turns the incarnation check into a
    /// separate read below it — a node deleted and re-created between that read and the delete is
    /// removed, the defect the incarnation exists to close.
    /// </summary>
    [Fact]
    public void EveryDecoratorThatForwardsTheCompareAndDelete_ForwardsTheIncarnationAwareOne()
    {
        var forwarding = Decorators()
            .Where(t => DeclaresMethod(t, nameof(IStorageAdapter.DeleteIfVersionAtMost)))
            .ToList();
        forwarding.Count.Should().BeGreaterThanOrEqualTo(3,
            "the production chain's decorators forward the compare-and-delete; fewer means the predicate "
            + $"stopped matching. Saw: {string.Join(", ", forwarding.Select(t => t.Name))}");

        var downgrading = forwarding
            .Where(t => !DeclaresMethod(t, nameof(IStorageAdapter.DeleteIfIncarnationAtMost)))
            .Select(t => $"{t.FullName} forwards DeleteIfVersionAtMost but declares no DeleteIfIncarnationAtMost")
            .ToList();
        downgrading.Should().BeEmpty(
            "a decorator that forwards the compare-and-delete must forward the incarnation-aware one too. "
            + "Offenders:\n  " + string.Join("\n  ", downgrading));

        DeclaresMethod(typeof(CompareAndDeleteForwardingDouble), nameof(IStorageAdapter.DeleteIfIncarnationAtMost))
            .Should().BeFalse("mutation arm: a double forwarding only the version check is flagged");
    }

    /// <summary>Forwards the compare-and-delete — the shape that rule wants.</summary>
    private sealed class CompareAndDeleteForwardingDouble(IStorageAdapter inner) : InertDecorator(inner)
    {
        public IObservable<bool> DeleteIfVersionAtMost(string path, long maxVersion, JsonSerializerOptions options)
            => Inner.DeleteIfVersionAtMost(path, maxVersion, options);
    }

    private static bool ForwardsTheFeed(Type type) => DeclaresProperty(type, nameof(IStorageAdapter.Changes));

    private static bool HidesTheGaps(Type type) => !DeclaresProperty(type, nameof(IStorageAdapter.ChangeFeedGaps));

    /// <summary>Forwards the feed but inherits the gap default — the mutation the gap rule must catch.</summary>
    private sealed class GapHidingDouble(IStorageAdapter inner) : InertDecorator(inner)
    {
        public IObservable<DataChangeNotification> Changes => Inner.Changes;
    }

    /// <summary>Forwards both halves of the feed — the shape the gap rule wants.</summary>
    private sealed class GapForwardingDouble(IStorageAdapter inner) : InertDecorator(inner)
    {
        public IObservable<DataChangeNotification> Changes => Inner.Changes;
        public IObservable<ChangeFeedGap> ChangeFeedGaps => Inner.ChangeFeedGaps;
    }

    /// <summary>
    /// 🚨 The scanner must actually FIND the decorators — a predicate that matched nothing would
    /// satisfy the test above on an empty set, which is the same defect one level up. Bound to a
    /// COUNT and to the SHAPE, never to specific type names: a guard that names symbols inherits
    /// every rename as a false failure.
    /// </summary>
    [Fact]
    public void TheScannerSeesTheDecoratorsItClaimsTo()
    {
        var decorators = Decorators();

        decorators.Count.Should().BeGreaterThanOrEqualTo(5,
            $"the production chain alone contributes three (SubtreeDeletionGuard, "
            + $"MonotonicWriteGuard, VersionWriting) and the provider-side wrappers two more; "
            + $"seeing fewer means the predicate stopped matching and the guard above is vacuous. "
            + $"Saw: {string.Join(", ", decorators.Select(t => t.Name))}");

        decorators.Should().OnlyContain(t => typeof(IStorageAdapter).IsAssignableFrom(t),
            "the set must be storage adapters, so the scanner is provably matching the right shape");
    }

    /// <summary>
    /// 🚨 Proven by MUTATION, on types planted right here: the SAME predicate must flag a decorator
    /// that omits the member and clear one that forwards it. Without this arm the guard could pass
    /// because <see cref="Declares"/> answers <c>true</c> for everything — a check that cannot fail
    /// is not a check.
    /// </summary>
    [Fact]
    public void TheRuleFlagsAForgetfulDecorator_AndClearsAForwardingOne()
    {
        IsDecorator(typeof(ForwardingDouble)).Should().BeTrue(
            "it is a concrete IStorageAdapter constructed over another one");
        IsDecorator(typeof(ForgetfulDouble)).Should().BeTrue(
            "it is the same shape — the difference the guard is about is the MEMBER, not the shape");

        Declares(typeof(ForwardingDouble)).Should().BeTrue(
            "it declares ReadMany, so the batch reaches the inner adapter");
        Declares(typeof(ForgetfulDouble)).Should().BeFalse(
            "it inherits the default instead of forwarding — exactly the omission the guard exists "
            + "to catch, and the arm that proves the guard CAN fail");
    }

    /// <summary>A decorator that forwards the batch — the shape the rule wants.</summary>
    private sealed class ForwardingDouble(IStorageAdapter inner) : InertDecorator(inner)
    {
        public IObservable<MeshNode> ReadMany(IReadOnlyCollection<string> paths, JsonSerializerOptions options)
            => Inner.ReadMany(paths, options);
    }

    /// <summary>A decorator that does not — the mutation the rule must catch.</summary>
    private sealed class ForgetfulDouble(IStorageAdapter inner) : InertDecorator(inner);

    /// <summary>Everything a decorator must implement, doing nothing; the arms differ only in
    /// whether they declare <c>ReadMany</c>.</summary>
    private abstract class InertDecorator(IStorageAdapter inner) : IStorageAdapter
    {
        /// <summary>The wrapped adapter, exposed so a derived arm can forward to it without
        /// capturing the primary-constructor parameter a second time (CS9107).</summary>
        protected IStorageAdapter Inner => inner;

        public IObservable<MeshNode?> Read(string path, JsonSerializerOptions options)
            => inner.Read(path, options);

        public IObservable<MeshNode?> Write(MeshNode node, JsonSerializerOptions options)
            => inner.Write(node, options);

        public IObservable<string> Delete(string path) => inner.Delete(path);

        public IObservable<(IEnumerable<string> NodePaths, IEnumerable<string> DirectoryPaths)> ListChildPaths(
            string? parentPath)
            => inner.ListChildPaths(parentPath);

        public IObservable<bool> Exists(string path) => inner.Exists(path);

        public IObservable<object> GetPartitionObjects(
            string nodePath, string? subPath, JsonSerializerOptions options)
            => inner.GetPartitionObjects(nodePath, subPath, options);

        public IObservable<System.Reactive.Unit> SavePartitionObjects(
            string nodePath, string? subPath, IReadOnlyCollection<object> objects, JsonSerializerOptions options)
            => inner.SavePartitionObjects(nodePath, subPath, objects, options);

        public IObservable<System.Reactive.Unit> DeletePartitionObjects(string nodePath, string? subPath = null)
            => inner.DeletePartitionObjects(nodePath, subPath);

        public IObservable<DateTimeOffset?> GetPartitionMaxTimestamp(string nodePath, string? subPath = null)
            => inner.GetPartitionMaxTimestamp(nodePath, subPath);
    }
}
