using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using MeshWeaver.Data;
using MeshWeaver.Data.Serialization;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Messaging.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Mesh;

/// <summary>
/// What a node's hub knows about the STORED state of its own node (#9133): the hub's newest own state that
/// is in the store, and the version of the row holding it. One per hub.
///
/// <para>Two hubs of one node can overlap for a moment (<c>Doc/Architecture/PodHubClaimReassertion</c> →
/// "#9133"). Each then saves whole nodes built on its own copy, so a save must say which row it was built on.
/// That is what this state answers; <see cref="OwnNodeSave"/> uses it.</para>
/// </summary>
internal sealed class OwnNodeStoreState
{
    /// <param name="Reference">The hub's newest own state that is contained in the row.</param>
    /// <param name="RowVersion">The version of the row containing it.</param>
    /// <param name="Diverged">The row also holds another writer's changes this hub has not taken over.</param>
    internal sealed record Known(MeshNode Reference, long RowVersion, bool Diverged);

    /// <param name="Written">The node a conditional write carried.</param>
    /// <param name="Reference">The own state it contains.</param>
    /// <param name="OwnStamp">False when the node still carries the stamp of the state it was made on, as a
    /// change sent as data does. Another hub's change can then have the same stamp, and only the content tells.</param>
    private sealed record Attempt(MeshNode Written, MeshNode Reference, bool OwnStamp);

    private const int MaxAttempts = 16;
    private readonly object gate = new();
    private Known? known;
    private MeshNode? deferred;
    // Writes whose answer is not known to this hub: still running, cut off, or refused.
    private ImmutableList<Attempt> attempts = [];

    /// <summary>What is known to be stored, or null when nothing was loaded or saved yet.</summary>
    /// <param name="path">The path about to be saved; another path's state is never returned.</param>
    internal Known? For(string path)
    {
        lock (gate)
            return known is { } k && string.Equals(k.Reference.Path, path, StringComparison.OrdinalIgnoreCase)
                ? k
                : null;
    }

    /// <summary>The hub's memory now holds exactly the stored row <paramref name="row"/>.</summary>
    internal void TookOver(MeshNode? row)
    {
        lock (gate)
        {
            // A row without a version cannot be named in a condition: such a node is saved unconditionally once.
            known = row is { Version: > 0 } ? new Known(row, row.Version, false) : null;
            deferred = null;
            attempts = [];
        }
    }

    /// <summary>
    /// Whether taking over <paramref name="row"/> has to wait, because the hub holds a change
    /// (<paramref name="heldVersion"/>) that no stored row contains yet: replacing it would lose a change
    /// that was confirmed. The save of that change merges with the row, and the hub takes the result over.
    ///
    /// <para>This includes the hub's OWN merged row: it can have a higher version than a change made while it
    /// was being stored, and does not contain it. And a row older than the known one is never taken over.</para>
    /// </summary>
    internal bool Defers(MeshNode row, long heldVersion)
    {
        lock (gate)
        {
            if (known is not { } k
                || !string.Equals(k.Reference.Path, row.Path, StringComparison.OrdinalIgnoreCase)
                || OwnNodeSave.IsLaterIncarnation(row, k.Reference))
                return false;
            if (row.Version < k.RowVersion)
                return true;
            if (heldVersion <= k.Reference.Version)
                return false;
            // The known row itself needs no note: while it holds another writer's changes, the next save
            // reads it again and hands it over.
            if (row.Version > k.RowVersion && (deferred is null || deferred.Version < row.Version))
                deferred = row;
            return true;
        }
    }

    /// <summary>Notes a write about to be sent, so its row is recognised when the answer is lost.</summary>
    internal void Attempting(MeshNode written, MeshNode reference)
    {
        lock (gate)
        {
            // Neither the stored state nor an earlier version whose answer is still out carries this stamp:
            // another hub can have loaded either one and made its change on it.
            var ownStamp = (known is null || !SameStamp(known.Reference, written))
                && attempts.All(a => a.Written.Version == written.Version || !SameStamp(a.Written, written));
            attempts = attempts.Add(new Attempt(written, reference, ownStamp));
            if (attempts.Count > MaxAttempts)
                attempts = attempts.RemoveAt(0);
        }
    }

    private static bool SameStamp(MeshNode a, MeshNode b)
        => StorageIncarnation.Normalize(a.LastModified) == StorageIncarnation.Normalize(b.LastModified);

    /// <summary>The own state contained in <paramref name="row"/> when this hub wrote that row.</summary>
    internal MeshNode? OwnStateIn(MeshNode row, JsonSerializerOptions options, out bool diverged)
    {
        ImmutableList<Attempt> sent;
        lock (gate)
            sent = attempts;
        var match = sent.LastOrDefault(a => OwnNodeSave.IsSameWrite(a.Written, row, options, a.OwnStamp));
        diverged = match is not null && !ReferenceEquals(match.Written, match.Reference);
        return match?.Reference;
    }

    /// <summary>The store holds <paramref name="reference"/> in the row at <paramref name="rowVersion"/>.
    /// Never moves backwards: two saves of one hub can be answered in either order.</summary>
    /// <returns>A row whose take-over waited for this save, or null.</returns>
    internal MeshNode? Stored(MeshNode reference, long rowVersion, bool diverged)
    {
        lock (gate)
        {
            // The same row with a newer reference: that change added nothing to the row. Or with the second of
            // two states this hub has at one version, which replaced the first. Answers can come in either order.
            if (known is null || rowVersion > known.RowVersion
                || (rowVersion == known.RowVersion && reference.Version >= known.Reference.Version))
                known = new Known(reference, rowVersion, diverged);
            attempts = attempts.RemoveAll(a => a.Written.Version <= known.RowVersion);
            var waiting = deferred;
            deferred = null;
            return waiting is not null && waiting.Version > known.RowVersion ? waiting : null;
        }
    }
}

/// <summary>
/// A node hub's save of its OWN node (#9133), used by all three save points: the flush a patch is confirmed
/// on, the sampled save, and the save of a closing hub.
///
/// <para>The write is conditional on the row the hub's copy was built on. In the ordinary case that is ONE
/// statement, like the unconditional write it replaces. When the row moved, the row is read and the two
/// changes are merged against their common base: changes to different members both survive; for a member
/// both sides changed, the stored value stays and a <c>write-conflict-…</c> activity is recorded under the
/// node. A row that is gone, or that belongs to a node created later at the path, is never written.</para>
/// </summary>
internal static class OwnNodeSave
{
    /// <summary>How often a save is tried again because the row moved meanwhile.</summary>
    internal const int MaxTries = 5;

    /// <summary>The outcome of a save.</summary>
    /// <param name="Row">The stored row that now contains the state.</param>
    /// <param name="Merged">True when the row also holds another writer's changes.</param>
    internal sealed record Saved(MeshNode Row, bool Merged);

    /// <summary>Saves <paramref name="mine"/>; emits null when no store owns the path.</summary>
    /// <param name="storage">The hub's store.</param>
    /// <param name="hub">The node's hub.</param>
    /// <param name="state">What the hub knows about the stored row. Passed in, not resolved here: a closing
    /// hub saves after its services are gone.</param>
    /// <param name="mine">The hub's state to save.</param>
    /// <param name="options">The hub's serializer options.</param>
    /// <param name="logger">Names a merge and a conflict.</param>
    internal static IObservable<Saved?> SaveOwnNode(
        this IStorageAdapter storage, IMessageHub hub, OwnNodeStoreState? state, MeshNode mine,
        JsonSerializerOptions options, ILogger? logger)
        => storage.SaveOwnNode(state, mine, options, logger, row => TakeOver(hub, row, logger));

    /// <summary>The save itself; <paramref name="takeOver"/> receives a stored row the hub's memory has to
    /// take over.</summary>
    internal static IObservable<Saved?> SaveOwnNode(
        this IStorageAdapter storage, OwnNodeStoreState? state, MeshNode mine,
        JsonSerializerOptions options, ILogger? logger, Action<MeshNode> takeOver)
    {
        return state is null
            ? Unconditional()
            : Observable.Defer(() => state.For(mine.Path) is null ? Unconditional() : Try(1))
                .Do(saved =>
                {
                    if (saved?.Merged == true)
                        takeOver(saved.Row);
                });

        // Nothing is known about the row (a node that was never stored, or one without a version).
        IObservable<Saved?> Unconditional() => storage.Write(mine, options)
            .Select(saved =>
            {
                if (saved is null)
                    return null;
                if (state is not null && saved.Version == mine.Version && saved.Version > 0)
                    Confirm(mine, mine.Version, diverged: false);
                return new Saved(saved, false);
            });

        void Confirm(MeshNode reference, long rowVersion, bool diverged)
        {
            if (state!.Stored(reference, rowVersion, diverged) is null)
                return;
            // A row waited for this save. It is read again: the one that was reported contains this save only if
            // the store holds it, which is not certain when another provider reported it or the store was set back.
            storage.Read(mine.Path, LosslessRead.Of(options)).Take(1).Subscribe(
                row =>
                {
                    if (row is not null && row.Version > rowVersion)
                        takeOver(row);
                },
                ex => logger?.LogWarning(ex,
                    "[SaveMeshNode] {Path}: a newer stored row could not be read. The next save merges with it", mine.Path));
        }

        IObservable<Saved?> Try(int attempt) => Observable.Defer(() =>
        {
            if (state!.For(mine.Path) is not { } known)
                return Unconditional();
            // A newer own state is stored already, and it contains this one.
            if (mine.Version < known.Reference.Version)
                return Observable.Return<Saved?>(new Saved(known.Reference, false));
            if (mine.Version == known.Reference.Version
                && IsSameWrite(mine, known.Reference, options, trustStamp: false))
                return Observable.Return<Saved?>(new Saved(known.Reference, false));
            // Two states of one hub can have one version: a node stored at version 0 is saved as version 1, and
            // its first change is version 1 too. The version then does not tell this hub's row from another
            // hub's, so the row is read.
            return known.Diverged || mine.Version <= known.RowVersion
                ? Reconcile(attempt, known)
                : Conditional(mine, mine, known.RowVersion, () => Reconcile(attempt, known, known.RowVersion));
        });

        // `node` is what is written; `reference` is the own state it contains.
        IObservable<Saved?> Conditional(
            MeshNode node, MeshNode reference, long expected, Func<IObservable<Saved?>> ifRefused)
            => Observable.Defer(() =>
                {
                    state!.Attempting(node, reference);
                    return storage.WriteIfVersion(node, expected, options);
                })
                .Take(1)
                .SelectMany(applied =>
                {
                    if (applied is null)
                        return Observable.Return<Saved?>(null);
                    if (applied is false)
                        return ifRefused();
                    var merged = !ReferenceEquals(node, reference);
                    Confirm(reference, node.Version, merged);
                    return Observable.Return<Saved?>(new Saved(node, merged));
                });

        // Reads the row and decides again; the bound is here because only a moved row leads back to it.
        // `refusedAt` is the version a conditional write has just been refused at.
        IObservable<Saved?> Reconcile(int attempt, OwnNodeStoreState.Known known, long? refusedAt = null)
            => attempt > MaxTries
                ? Observable.Throw<Saved?>(new OwnNodeSaveContendedException(mine.Path, mine.Version, MaxTries))
                : storage.Read(mine.Path, LosslessRead.Of(options)).Take(1).DefaultIfEmpty().SelectMany(row =>
            {
                if (row is null || IsLaterIncarnation(row, mine))
                    return Observable.Throw<Saved?>(new NodeDeletedUpdateRefusedException(mine.Path));
                // An own write whose answer is still out, or was lost, moved the row: no other writer.
                if (state!.OwnStateIn(row, options, out var diverged) is { } own)
                {
                    Confirm(own, row.Version, diverged);
                    return diverged && own.Version >= mine.Version
                        ? Observable.Return<Saved?>(new Saved(row, true))
                        : Try(attempt + 1);
                }
                // Another save of this hub was stored meanwhile; it may contain this state already.
                if (!ReferenceEquals(state.For(mine.Path), known))
                    return Try(attempt + 1);
                // Refused although the row reads as expected: a read-only provider serves it and the writable
                // store has none yet. Condition 0 stores the first one there, unless another hub was faster.
                var expected = row.Version == refusedAt ? 0 : row.Version;
                // The store is BEHIND what the hub loaded, or unchanged: the hub's state contains the row.
                return row.Version < known.RowVersion
                       || (row.Version == known.RowVersion && !known.Diverged
                           && (mine.Version > known.Reference.Version
                               || IsSameWrite(known.Reference, row, options, trustStamp: false)))
                    ? Conditional(mine, mine, expected, () => Reconcile(attempt + 1, known, expected))
                    : MergeInto(attempt, known, row, expected);
            });

        IObservable<Saved?> MergeInto(int attempt, OwnNodeStoreState.Known known, MeshNode row, long expected)
        {
            var merge = Merge(known.Reference, row, mine, options);
            logger?.LogWarning(
                "[SaveMeshNode] {Path}: the stored version {RowVersion} is not the one this hub's version {Version} "
                + "was built on, so the two were merged. Changed on both sides, the stored value kept: {Conflicts}",
                mine.Path, row.Version, mine.Version,
                merge.Conflicts.IsEmpty ? "(none)" : string.Join(", ", merge.Conflicts));
            IObservable<Saved?> stored;
            if (merge.Node is null)
            {
                Confirm(mine, row.Version, diverged: true);
                stored = Observable.Return<Saved?>(new Saved(row, true));
            }
            else
                stored = Conditional(merge.Node, mine, expected, () => Reconcile(attempt + 1, known, expected));
            return merge.Conflicts.IsEmpty
                ? stored
                // Recorded once the merge is stored, and before the save is answered.
                : stored.SelectMany(saved => saved is { Merged: true }
                        && (merge.Node is null || ReferenceEquals(saved.Row, merge.Node))
                    ? WriteConflictRecord.Write(storage, mine.Path, mine.Version, row, [], merge.Conflicts, options, logger)
                        .Select(_ => (Saved?)saved)
                    : Observable.Return(saved));
        }
    }

    /// <summary>The hub's memory takes over the stored row; never on a hub that is closing.</summary>
    private static void TakeOver(IMessageHub hub, MeshNode row, ILogger? logger)
    {
        if (hub.RunLevel > MessageHubRunLevel.Started)
            return;
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        // Infrastructure, like every other own-node adoption: the row is already stored.
        using (accessService?.ImpersonateAsSystem())
            hub.GetWorkspace().GetMeshNodeStream().AdoptPersisted(row).Subscribe(
                _ => { },
                ex => logger?.LogWarning(ex,
                    "[SaveMeshNode] {Path}: the stored version {Version} could not be taken over", row.Path, row.Version));
    }

    /// <summary>Whether <paramref name="row"/> belongs to a node created later at the path.</summary>
    internal static bool IsLaterIncarnation(MeshNode row, MeshNode mine)
        => row.CreatedDate != default && mine.CreatedDate != default
           && StorageIncarnation.Normalize(row.CreatedDate) > StorageIncarnation.Normalize(mine.CreatedDate);

    /// <summary>Whether <paramref name="row"/> is the row <paramref name="written"/> produced: the same
    /// version with the same stamp, or the same content. The stamp is compared at the precision stores keep.</summary>
    /// <param name="written">The node a write carried.</param>
    /// <param name="row">The stored row.</param>
    /// <param name="options">The hub's serializer options.</param>
    /// <param name="trustStamp">False when another writer can have produced the same stamp.</param>
    internal static bool IsSameWrite(
        MeshNode written, MeshNode row, JsonSerializerOptions options, bool trustStamp = true)
        => written.Version == row.Version
           && ((trustStamp && written.LastModified != default
                && StorageIncarnation.Normalize(written.LastModified) == StorageIncarnation.Normalize(row.LastModified)
                && string.Equals(written.LastModifiedBy, row.LastModifiedBy, StringComparison.Ordinal))
               || JsonNode.DeepEquals(WithoutStamps(written, options), WithoutStamps(row, options)));

    private static JsonObject WithoutStamps(MeshNode node, JsonSerializerOptions options)
    {
        var json = Json(node, options);
        foreach (var member in Stamps)
            json.Remove(Key(member, options));
        return json;
    }

    private static readonly ImmutableArray<string> Stamps =
    [
        nameof(MeshNode.Version), nameof(MeshNode.LastModified), nameof(MeshNode.LastModifiedBy),
        nameof(MeshNode.CreatedDate)
    ];

    private static string Key(string member, JsonSerializerOptions options)
        => options.PropertyNamingPolicy?.ConvertName(member) ?? member;

    private static JsonObject Json(MeshNode node, JsonSerializerOptions options)
        => JsonSerializer.SerializeToNode(node, typeof(MeshNode), options)!.AsObject();

    /// <summary>
    /// Applies what changed from <paramref name="reference"/> to <paramref name="mine"/> onto
    /// <paramref name="row"/>. <c>Node</c> is null when that changes nothing in the row.
    /// </summary>
    internal static (MeshNode? Node, ImmutableList<string> Conflicts) Merge(
        MeshNode reference, MeshNode row, MeshNode mine, JsonSerializerOptions options)
    {
        var before = WithoutStamps(reference, options);
        var live = WithoutStamps(row, options);
        var merged = live.DeepClone().AsObject();
        var patch = MeshNodeStreamHandle.ComputeMergePatchDiff(before, WithoutStamps(mine, options));
        var conflicts = ImmutableList.CreateBuilder<string>();
        MeshNodePatchMerge.Apply(merged, patch, MeshNodePatchMerge.ExtractBaseValues(before, patch), conflicts.Add);
        if (JsonNode.DeepEquals(merged, live))
            return (null, conflicts.ToImmutable());
        // Lossless: this state is stored, so a field that only a newer build of the content type knows must
        // not be dropped by the build this hub runs (#9604).
        MeshNode? node;
        using (ContentMemberCoverage.Lossless())
            node = merged.Deserialize<MeshNode>(options);
        if (node is null)
            throw new JsonException($"The merged state of '{mine.Path}' could not be read back.");
        return (node with
        {
            CreatedDate = row.CreatedDate,
            LastModified = DateTimeOffset.UtcNow,
            LastModifiedBy = mine.LastModifiedBy,
            Version = MeshNode.NextVersion(Math.Max(row.Version, mine.Version))
        }, conflicts.ToImmutable());
    }
}

/// <summary>
/// Reads typed content inside <see cref="ContentMemberCoverage.Lossless"/>. That scope is bound to the thread
/// that deserializes, and a store does that on a thread of its own, so the scope travels in the options.
/// </summary>
internal sealed class LosslessRead(ObjectPolymorphicConverter typed) : JsonConverter<object>
{
    /// <summary>The hub's options, keeping fields that only a newer build of a content type knows.</summary>
    /// <param name="options">The hub's serializer options.</param>
    internal static JsonSerializerOptions Of(JsonSerializerOptions options)
    {
        if (options.Converters.OfType<ObjectPolymorphicConverter>().FirstOrDefault() is not { } typed)
            return options;
        var lossless = new JsonSerializerOptions(options);
        lossless.Converters.Insert(0, new LosslessRead(typed));
        return lossless;
    }

    /// <inheritdoc />
    public override bool CanConvert(Type typeToConvert) => typed.CanConvert(typeToConvert);

    /// <inheritdoc />
    public override object? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using (ContentMemberCoverage.Lossless())
            return typed.Read(ref reader, typeToConvert, options);
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, object value, JsonSerializerOptions options)
        => typed.Write(writer, value, options);
}

/// <summary>
/// A node's state could not be saved because its row kept moving: every try found another writer's newer row.
/// The state is NOT stored.
/// </summary>
internal sealed class OwnNodeSaveContendedException(string path, long version, int tries)
    : InvalidOperationException(
        $"Version {version} of '{path}' was NOT saved: the stored row was changed by another writer during each of "
        + $"{tries} tries.");
