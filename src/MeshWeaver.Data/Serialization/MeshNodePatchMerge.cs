using System.Linq;
using System.Text.Json.Nodes;

namespace MeshWeaver.Data.Serialization;

/// <summary>
/// Type-aware THREE-WAY merge of a cross-hub MeshNode patch against the owner's LIVE state, using the
/// writer's BASE values (shipped on the patch). It is the owner-side answer to the reordered/stale
/// cross-hub write: two concurrent <c>stream.Update</c> patches can arrive out of send-order, and a
/// naive last-write-wins merge lets the later-arriving but chronologically OLDER patch flap a field
/// back to a stale value (the compile-heavy NodeType flake — the release watcher then re-reads the
/// flapped trigger and skips the recompile). This merge resolves each changed leaf against BOTH the
/// live value and the writer's base, so order no longer matters:
/// <list type="bullet">
///   <item><b>Unchanged since base</b> (<c>live == base</c>): apply the patch value — no conflict,
///     identical to the plain RFC&#160;7396 merge. This is the overwhelmingly common path.</item>
///   <item><b>String changed on BOTH sides</b>: "always mergeable" — rebase the writer's splice over the
///     intervening edit via <see cref="StringDelta"/>. Disjoint edits both land; an overlapping edit
///     keeps the newer LIVE value (resolve-by-version).</item>
///   <item><b>Scalar / structural changed on BOTH sides</b>: REFUSE — keep the newer live value and drop
///     the stale patch value. Two concurrent <c>int</c>/<c>double</c>/<c>bool</c>/<c>enum</c>/<c>date</c>
///     writes are not mergeable. This SUBSUMES the <c>RequestedReleaseAt</c> monotonic guard: a
///     flapped-back older trigger is simply a refused stale scalar.</item>
/// </list>
/// <para>When no base was carried for a leaf there is no conflict signal, so the patch value applies —
/// which preserves the legacy merge for any sender that does not ship base values. A leaf the writer's
/// base provably LACKED is different (#9600): <see cref="ExtractBaseValues(JsonObject, JsonObject)"/> lists it under the
/// reserved <see cref="AbsentKey"/> member, and the owner then treats "live now holds a value that is
/// neither the default nor the patch value" as a conflict — the owner gained the field after the writer
/// read, so the writer's value must not silently replace it.</para>
/// </summary>
public static class MeshNodePatchMerge
{
    /// <summary>
    /// Reserved member of a base-values object listing the keys (at that object level) that the
    /// writer's base did NOT hold (#9600). Its value is an array of key names, or <c>true</c> for
    /// "every key at this level" (a nested object the base lacked as a whole). Owners that predate it
    /// look base values up by PATCH key only, and no patch carries this key, so they ignore it.
    /// </summary>
    public const string AbsentKey = "$absentAtBase";

    /// <summary>
    /// Reserved top-level member of a base-values object carrying the VERSION of the node the writer
    /// diffed against, shipped whenever an <see cref="AbsentKey"/> marker is. An owner whose live
    /// version still equals it has not moved since the writer read, so nothing can have been GAINED
    /// since the base and the absence markers are dropped (<see cref="DropAbsenceIfUnmoved"/>). That
    /// keeps a representational difference — one side holding an explicit default the other's
    /// serializer omits — from ever being read as a conflict once the writer's copy is current.
    /// </summary>
    public const string BaseVersionKey = "$baseVersion";

    /// <summary>
    /// Applies <paramref name="patch"/> (a full-value RFC&#160;7396 merge patch) onto
    /// <paramref name="live"/> IN PLACE, resolving conflicts against <paramref name="baseValues"/> (the
    /// writer's old value at exactly the changed leaves; may be <c>null</c>). Calls
    /// <paramref name="onRefuse"/> with the field name when a non-mergeable scalar conflict is dropped.
    /// </summary>
    public static void Apply(
        JsonObject live,
        JsonObject patch,
        JsonObject? baseValues,
        Action<string>? onRefuse = null)
    {
        foreach (var kvp in patch.ToArray())
        {
            var key = kvp.Key;
            var patchVal = kvp.Value;
            var liveVal = live[key];
            if (key == AbsentKey || key == BaseVersionKey)
                continue; // never a field — a marker that only base values carry
            var hasBase = baseValues is not null
                && baseValues.TryGetPropertyValue(key, out var baseRaw) && baseRaw is not null;
            var baseVal = hasBase ? baseValues![key] : null;
            var absentAtBase = !hasBase && IsAbsentAtBase(baseValues, key);

            // SPLICED string leaf — resolved before every other branch: its patch value is a marker
            // object, not the field's value, so no generic rule below may touch it.
            if (PatchStringSplice.TryDecode(patchVal, out var splice))
            {
                ApplySplice(live, key, splice, liveVal, baseVal, onRefuse);
                continue;
            }

            // Nested object on patch AND live → recurse (deep three-way merge).
            if (patchVal is JsonObject patchObj && liveVal is JsonObject liveObj)
            {
                // A nested object the writer's base lacked as a WHOLE: every leaf under it was absent
                // at base, so the recursion carries that fact down instead of "no base at all".
                Apply(liveObj, patchObj,
                    baseVal as JsonObject ?? (absentAtBase ? AllAbsent() : null), onRefuse);
                continue;
            }

            // 🚨 The writer's base provably LACKED this field (#9600). Without the marker this was
            // the "no base signal" branch below, so a value the OWNER gained after the writer read —
            // a hand correction, another writer's add — was overwritten with no conflict and no
            // re-run of the writer's lambda. Absent ≡ default (the serializer suppresses defaults),
            // so a live value that is still absent or default-like has not moved since the base;
            // only a live value that is neither default nor the patch value is a conflict.
            if (absentAtBase && !IsDefaultLike(liveVal) && !JsonNode.DeepEquals(patchVal, liveVal))
            {
                // Arrays merge by element identity against an EMPTY base: both sides' additions land.
                if (patchVal is JsonArray addedArr && liveVal is JsonArray gainedArr)
                {
                    live[key] = MergeArray(gainedArr, addedArr, []);
                    continue;
                }
                onRefuse?.Invoke(key);
                continue;
            }

            // No base signal (no base carried / base absent and live unmoved), OR field UNCHANGED
            // since base → no conflict → apply the writer's value (null patch value removes the key,
            // per RFC 7396).
            if (!hasBase || JsonNode.DeepEquals(liveVal, baseVal))
            {
                if (patchVal is null)
                    live.Remove(key);
                else
                    live[key] = patchVal.DeepClone();
                continue;
            }

            // 🚨 NOT A CONFLICT: the writer's value is ALREADY the live value. `live != base` only
            // says the owner moved since the writer read; it does not say the two DISAGREE. When the
            // patch and the live value are the same, applying it is a no-op and refusing it invents a
            // conflict out of nothing — including the commonest shape of all, an RFC 7396 REMOVAL
            // (patch null) of a key the owner has already removed.
            //
            // That invention is expensive, because a refusal is no longer only a dropped field: since
            // "a PARTIAL merge refusal is still a refusal" (#2463/#2840) it NACKs Conflict on a write
            // that LANDED, and Conflict's remedy is to re-run the caller's update lambda
            // (MeshNodeStreamHandle.UpdateRemote's re-enqueue, MeshNodeStreamCache's conflict retry).
            // A lambda that performs a RELATIVE mutation — truncate at an index, drop a tail — then
            // performs it a second and third time against a node that has already moved on. Measured
            // on MeshWeaver.Plugins#1009: a chat resubmit whose patch set Status/ActiveMessageId/
            // ExecutionStartedAt to EXACTLY what the owner already held was refused three times, the
            // write was re-run three times, and the thread's Messages list oscillated
            // [u,r] → [] → [u,r'] → [r'] → [r',u,r''] → … losing cells and scrambling order.
            //
            // Checked before the string and array resolutions as well: an identical string needs no
            // splice rebase (and an overlapping-delta pair would REFUSE it), and an identical array
            // needs no element merge.
            if (JsonNode.DeepEquals(patchVal, liveVal))
                continue;

            // CONFLICT: the field changed on the owner since the writer's base.
            // String on all three → rebase the writer's edit over the intervening edit and merge.
            if (TryGetString(patchVal, out var newStr)
                && TryGetString(liveVal, out var liveStr)
                && TryGetString(baseVal, out var baseStr))
            {
                var writerDelta = StringDelta.Compute(baseStr, newStr);
                if (writerDelta.IsEmpty)
                    continue; // writer didn't actually change the string → keep live
                var interveningDelta = StringDelta.Compute(baseStr, liveStr);
                if (StringDelta.Overlaps(writerDelta, interveningDelta))
                {
                    onRefuse?.Invoke(key); // overlapping edits → resolve-by-version: keep newer live
                    continue;
                }
                live[key] = JsonValue.Create(
                    StringDelta.ApplyAll(baseStr, new[] { interveningDelta, writerDelta }));
                continue;
            }

            // Array changed on BOTH sides → THREE-WAY MERGE by element identity (do NOT refuse): apply the
            // writer's delta vs base (its additions + removals) onto the owner's LIVE array. This lands an
            // intentional cross-hub array overwrite — a chat appended to the thread inbox
            // (PendingUserMessages), or a resubmit's replaced pending message — WITHOUT re-adding elements
            // the owner already drained (live is the truth for removals) and WITHOUT dropping the writer's
            // addition. A stale-base race (the writer's cached base lagged the owner under load) is exactly
            // the FALSE conflict the old blanket REFUSE turned into a silently-dropped submission
            // (RapidSubmits_PileUpAndAllIngest / OrleansResubmitDeadlock). Identity = whole-element value
            // equality (covers string arrays like IngestedMessageIds and object arrays like
            // PendingUserMessages). Scalars below still REFUSE — the monotonic flap guard is unchanged.
            if (patchVal is JsonArray patchArr && liveVal is JsonArray liveArr && baseVal is JsonArray baseArr)
            {
                live[key] = MergeArray(liveArr, patchArr, baseArr);
                continue;
            }

            // Non-string, non-array conflict (int/double/bool/enum/date/shape change) → REFUSE: keep live.
            // Two concurrent scalar writes aren't mergeable; this is the RequestedReleaseAt-class flap guard.
            onRefuse?.Invoke(key);
        }
    }

    /// <summary>
    /// Resolves a leaf the writer encoded as a <see cref="PatchStringSplice"/>.
    ///
    /// <para>The splice's offsets were computed against the writer's base, so they only address the
    /// right characters while the owner's live text IS that base. The base fingerprint decides:</para>
    /// <list type="bullet">
    ///   <item><b>Fingerprint matches live</b> → apply the splice. The result is provably the exact
    ///     string a full-value patch would have written — the splice is a pure encoding win.</item>
    ///   <item><b>Fingerprint does not match</b> → the owner changed the field since the writer's
    ///     base. REFUSE: keep the newer live value and report, which NACKs <c>Conflict</c> and
    ///     re-runs the writer's update lambda against the fresh state (the same self-healing route a
    ///     refused scalar takes). A splice is never applied at an offset the fingerprint did not
    ///     vouch for, so concurrent splices from two mirrors cannot corrupt the text — the loser is
    ///     re-diffed, never interleaved blind.</item>
    ///   <item><b>A FULL base string carried alongside the splice</b> (a sender that did not
    ///     fingerprint) → the full three-way string rebase, identical to the whole-value path.</item>
    /// </list>
    /// </summary>
    private static void ApplySplice(
        JsonObject live, string key, StringDelta splice,
        JsonNode? liveVal, JsonNode? baseVal, Action<string>? onRefuse)
    {
        if (!TryGetString(liveVal, out var liveStr))
        {
            // Live is absent or no longer a string — the splice has nothing to anchor to.
            onRefuse?.Invoke(key);
            return;
        }

        if (PatchStringSplice.TryDecodeBase(baseVal, out var baseLength, out var fingerprint))
        {
            if (PatchStringSplice.BaseMatches(liveStr, baseLength, fingerprint))
            {
                live[key] = JsonValue.Create(splice.Apply(liveStr));
                return;
            }
            onRefuse?.Invoke(key);
            return;
        }

        if (TryGetString(baseVal, out var baseStr))
        {
            if (JsonNode.DeepEquals(liveVal, baseVal))
            {
                live[key] = JsonValue.Create(splice.Apply(liveStr));
                return;
            }
            var intervening = StringDelta.Compute(baseStr, liveStr);
            if (StringDelta.Overlaps(splice, intervening))
            {
                onRefuse?.Invoke(key);
                return;
            }
            live[key] = JsonValue.Create(StringDelta.ApplyAll(baseStr, new[] { intervening, splice }));
            return;
        }

        // No base signal at all: nothing vouches for the offsets. Refusing costs a re-diff;
        // splicing blind costs the user's text.
        onRefuse?.Invoke(key);
    }

    /// <summary>
    /// TWO-WAY sibling of <see cref="Apply"/>, for the one caller that has no base to rebase against: a
    /// write that lost a version race AT THE STORE. There the write-integrity chain holds only the two
    /// full objects — the durable row and the refused write — and no common ancestor, because the losing
    /// writer never shipped one (issue #971).
    ///
    /// <para><b>Why the three-way <see cref="Apply"/> cannot serve this.</b> Its whole classification
    /// turns on <c>live == base</c>. Handed <c>baseValues: null</c> it takes the "no conflict signal"
    /// branch and applies the patch WHOLESALE — i.e. the stale snapshot would overwrite the newer row,
    /// which is exactly the defect. There is no argument shape that makes <see cref="Apply"/> behave
    /// two-way, so the entry point is separate; the SEMANTICS are shared (same recursion, same
    /// <see cref="StringDelta"/>, same array-identity merge) so the two can never drift on the parts that
    /// are genuinely common.</para>
    ///
    /// <para><b>Resolution order</b> (the project's stated conflict policy): equal → nothing; nested
    /// object → recurse; array → UNION by element identity (<see cref="MergeArray"/> with an empty base,
    /// so no element is ever dropped — RFC&#160;7396's replace-the-array is what silently loses them);
    /// string where one side is a single-splice SUPERSET of the other → keep the superset, both writers'
    /// text survives; everything else (numbers, bools, dates, shape changes, and strings that diverged on
    /// both sides) → LATEST wins and <paramref name="onOverwritten"/> is called. That callback is the
    /// load-bearing half: latest-wins is acceptable, latest-wins invisibly is the bug.</para>
    ///
    /// <para>🚨 A key ABSENT from <paramref name="latest"/> is never adopted from <paramref name="stale"/>.
    /// The serializer suppresses defaults, so absence is ambiguous between "the newer writer removed it"
    /// and "its value is the default" — and under both readings the newer state is the one to keep.</para>
    /// </summary>
    /// <param name="latest">The durable object. Mutated IN PLACE into the merged result.</param>
    /// <param name="stale">The losing write's object.</param>
    /// <param name="prefix">Dotted member prefix used when reporting (e.g. <c>Content</c>).</param>
    /// <param name="onMerged">Called with the member path for each leaf where BOTH writers' content survived.</param>
    /// <param name="onOverwritten">Called with the member path for each leaf that was NOT auto-resolvable.</param>
    public static void ApplyTwoWay(
        JsonObject latest,
        JsonObject stale,
        string prefix,
        Action<string>? onMerged = null,
        Action<string>? onOverwritten = null)
    {
        foreach (var (key, staleVal) in stale.ToArray())
        {
            // Absent on the newer side → the newer state stands (see the default-suppression note).
            if (!latest.TryGetPropertyValue(key, out var liveVal))
                continue;
            if (JsonNode.DeepEquals(liveVal, staleVal))
                continue;

            var member = string.IsNullOrEmpty(prefix) ? key : $"{prefix}.{key}";

            if (liveVal is JsonObject liveObj && staleVal is JsonObject staleObj)
            {
                ApplyTwoWay(liveObj, staleObj, member, onMerged, onOverwritten);
                continue;
            }

            if (liveVal is JsonArray liveArr && staleVal is JsonArray staleArr)
            {
                // Union by element identity — MergeArray with an EMPTY base, which is precisely
                // "neither side can be shown to have removed anything, so keep every element".
                var union = MergeArray(liveArr, staleArr, []);
                if (!JsonNode.DeepEquals(union, liveVal))
                {
                    latest[key] = union;
                    onMerged?.Invoke(member);
                }
                continue;
            }

            if (TryGetString(liveVal, out var liveStr) && TryGetString(staleVal, out var staleStr))
            {
                if (TryMergeTwoWay(liveStr, staleStr, out var resolved))
                {
                    if (!string.Equals(resolved, liveStr, StringComparison.Ordinal))
                    {
                        latest[key] = JsonValue.Create(resolved);
                        onMerged?.Invoke(member);
                    }
                }
                else
                {
                    onOverwritten?.Invoke(member);
                }
                continue;
            }

            if (liveVal is null)
            {
                // An explicit JSON null on the newer side carries no content the stale writer could
                // have destroyed, so adopting its value keeps strictly more data.
                latest[key] = staleVal?.DeepClone();
                onMerged?.Invoke(member);
                continue;
            }

            onOverwritten?.Invoke(member);
        }
    }

    /// <summary>
    /// The base-less string rule, shared by <see cref="ApplyTwoWay"/> and the MeshNode-level members it
    /// cannot see (Name, Description, …). Returns <c>true</c> when the two strings auto-resolved, with
    /// <paramref name="resolved"/> set to the value to keep; <c>false</c> when they diverged on BOTH
    /// sides and the caller must apply latest-wins plus a warning.
    ///
    /// <para><see cref="StringDelta.Compute"/> reduces the pair to ONE splice (common prefix + common
    /// suffix stripped). A splice that only INSERTS means <paramref name="stale"/> contains
    /// <paramref name="latest"/> in full — take the superset and nothing is lost. A splice that only
    /// REMOVES means the reverse — keep latest, again nothing is lost. A splice that does both is a
    /// genuine divergence: with no common ancestor there is no way to tell an insertion by one writer
    /// from a deletion by the other, so it is not auto-resolvable.</para>
    ///
    /// <para>The superset case can resurrect text the newer writer deleted. That is accepted
    /// deliberately: the alternative silently destroys text an acked write added, which is the failure
    /// mode of record. Resurrection is visible in the content and reported; destruction is not.</para>
    /// </summary>
    public static bool TryMergeTwoWay(string? latest, string? stale, out string? resolved)
    {
        if (string.Equals(latest, stale, StringComparison.Ordinal) || string.IsNullOrEmpty(stale))
        {
            resolved = latest;
            return true;
        }
        if (string.IsNullOrEmpty(latest))
        {
            resolved = stale;               // latest carries nothing here — adopting loses nothing
            return true;
        }

        var delta = StringDelta.Compute(latest, stale);
        if (delta.Inserted.Length == 0)
        {
            resolved = latest;              // latest ⊃ stale
            return true;
        }
        if (delta.RemovedLength == 0)
        {
            resolved = stale;               // stale ⊃ latest — take the union
            return true;
        }

        resolved = latest;                  // diverged on both sides — caller warns
        return false;
    }

    /// <summary>
    /// Three-way array merge by whole-element value identity:
    /// <c>result = live − (base∖patch) + (patch∖base)</c> — keep every LIVE element the writer did NOT
    /// remove (in live order), then append the writer's additions (in patch order); de-duplicated. Lands
    /// the writer's intentional additions/removals without re-introducing elements the owner already
    /// dropped, so a stale-base cross-hub write no longer silently loses an inbox submission.
    /// </summary>
    private static JsonArray MergeArray(JsonArray live, JsonArray patch, JsonArray baseArr)
    {
        static bool Contains(JsonArray arr, JsonNode? el) => arr.Any(x => JsonNode.DeepEquals(x, el));
        var result = new JsonArray();
        foreach (var el in live)
        {
            // An element present at base but absent from the writer's patch is a writer REMOVAL.
            var removedByWriter = Contains(baseArr, el) && !Contains(patch, el);
            if (!removedByWriter && !Contains(result, el))
                result.Add(el?.DeepClone());
        }
        foreach (var el in patch)
        {
            // An element in the writer's patch but absent at base is a writer ADDITION.
            if (!Contains(baseArr, el) && !Contains(result, el))
                result.Add(el?.DeepClone());
        }
        return result;
    }

    /// <summary>
    /// Builds the BASE-values object to ship alongside a cross-hub patch: the writer's OLD value at
    /// exactly the leaves the <paramref name="patch"/> changes (mirroring its nested shape), read from
    /// <paramref name="baseNode"/>. A leaf absent at base (a writer-added field) is omitted — there is no
    /// old value to conflict with. Returns <c>null</c> when nothing comparable is carried (an empty base
    /// object would just be wire overhead).
    /// <para>🚨 A leaf the patch encoded as a SPLICE carries a compact FINGERPRINT of the base
    /// (<see cref="PatchStringSplice.EncodeBase"/>) instead of the whole old string. Without this the
    /// splice would be pointless: the base half alone would still re-ship the entire previous value on
    /// every write, leaving the round <c>O(ticks × length)</c>.</para>
    /// </summary>
    public static JsonObject? ExtractBaseValues(JsonObject baseNode, JsonObject patch)
        => ExtractBaseValues(baseNode, patch, versionKey: null);

    /// <summary>
    /// <see cref="ExtractBaseValues(JsonObject, JsonObject)"/> for a top-level node whose version is
    /// held under <paramref name="versionKey"/>: when any key is marked absent at base, the base's
    /// version travels too (<see cref="BaseVersionKey"/>), so the owner can tell "gained since the
    /// writer read" from "the writer's copy is current".
    /// </summary>
    public static JsonObject? ExtractBaseValues(JsonObject baseNode, JsonObject patch, string? versionKey)
    {
        var extracted = ExtractLevel(baseNode, patch);
        if (extracted is not null
            && versionKey is not null
            && HasAbsence(extracted)
            && baseNode.TryGetPropertyValue(versionKey, out var version)
            && version is not null)
            extracted[BaseVersionKey] = version.DeepClone();
        return extracted;
    }

    /// <summary>
    /// Owner side of <see cref="BaseVersionKey"/>: when the writer's base version equals the live
    /// version, the owner has not changed since the writer read it, so every absence marker is
    /// dropped (an absent key then applies as before). Returns <c>true</c> when markers were dropped.
    /// </summary>
    public static bool DropAbsenceIfUnmoved(JsonObject baseValues, JsonNode? liveVersion)
    {
        if (!baseValues.TryGetPropertyValue(BaseVersionKey, out var baseVersion)
            || baseVersion is null
            || liveVersion is null
            || !JsonNode.DeepEquals(baseVersion, liveVersion))
            return false;
        DropAbsence(baseValues);
        return true;

        static void DropAbsence(JsonObject level)
        {
            level.Remove(AbsentKey);
            foreach (var (_, child) in level.ToArray())
                if (child is JsonObject nested)
                    DropAbsence(nested);
        }
    }

    private static bool HasAbsence(JsonObject level) =>
        level.ContainsKey(AbsentKey)
        || level.Any(kv => kv.Value is JsonObject nested && HasAbsence(nested));

    private static JsonObject? ExtractLevel(JsonObject baseNode, JsonObject patch)
    {
        var result = new JsonObject();
        JsonArray? absent = null;
        foreach (var (key, patchVal) in patch)
        {
            if (!baseNode.TryGetPropertyValue(key, out var baseVal) || baseVal is null)
            {
                // Base lacked this field: no old value to compare, but the ABSENCE is itself the
                // signal the owner needs to tell "unchanged since base" from "gained since" (#9600).
                // An RFC 7396 removal of an absent key is a no-op and needs no marker.
                if (patchVal is not null)
                    (absent ??= new JsonArray()).Add(key);
                continue;
            }
            if (PatchStringSplice.TryDecode(patchVal, out _) && TryGetString(baseVal, out var spliceBase))
            {
                result[key] = PatchStringSplice.EncodeBase(spliceBase);
                continue;
            }
            if (patchVal is JsonObject patchObj && baseVal is JsonObject baseObj)
            {
                var sub = ExtractLevel(baseObj, patchObj);
                if (sub is not null)
                    result[key] = sub;
                continue;
            }
            result[key] = baseVal.DeepClone();
        }
        if (absent is not null)
            result[AbsentKey] = absent;
        return result.Count > 0 ? result : null;
    }

    /// <summary>
    /// Marks <paramref name="key"/> in <paramref name="baseValues"/> as carrying the LIVE value, so the
    /// three-way merge sees "unchanged since base". Used by the owner's monotonic resolutions
    /// (release trigger, audit stamp) whose conflicts are mergeable newest-wins — including when the
    /// writer's base lacked the field altogether.
    /// </summary>
    public static void RebaseOnto(JsonObject baseValues, string key, JsonNode? liveValue)
    {
        baseValues[key] = liveValue?.DeepClone();
        if (baseValues[AbsentKey] is JsonArray list)
        {
            foreach (var el in list.ToArray())
                if (el is JsonValue v && v.TryGetValue<string>(out var name) && name == key)
                    list.Remove(el);
        }
    }

    /// <summary>True when the writer's base values record <paramref name="key"/> as absent at base.</summary>
    public static bool IsAbsentAtBase(JsonObject? baseValues, string key)
    {
        if (baseValues is null || !baseValues.TryGetPropertyValue(AbsentKey, out var marker))
            return false;
        if (marker is JsonValue all && all.TryGetValue<bool>(out var every))
            return every;
        return marker is JsonArray list
            && list.Any(el => el is JsonValue v && v.TryGetValue<string>(out var name) && name == key);
    }

    private static JsonObject AllAbsent() => new() { [AbsentKey] = true };

    /// <summary>
    /// A value indistinguishable from ABSENT on the wire: the serializer suppresses defaults, so a
    /// field the base did not carry may simply have held its default. Such a live value has not
    /// moved since the base and is no conflict.
    /// </summary>
    private static bool IsDefaultLike(JsonNode? node) => node switch
    {
        null => true,
        JsonArray a => a.Count == 0,
        JsonObject => false,
        JsonValue v when v.TryGetValue<bool>(out var b) => !b,
        JsonValue v when v.TryGetValue<string>(out var s) =>
            s.Length == 0
            || s == "00000000-0000-0000-0000-000000000000"
            || s == "00:00:00" // a zero duration, or midnight
            || s == "0001-01-01"
            || s.StartsWith("0001-01-01T00:00:00", StringComparison.Ordinal),
        // Number kind regardless of the CLR type the node was built from (a parsed element, an int, a
        // double): JsonValue.TryGetValue<double> refuses an int-backed value, so compare the text.
        JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.Number =>
            decimal.TryParse(v.ToJsonString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var d) && d == 0,
        _ => false,
    };

    private static bool TryGetString(JsonNode? node, out string value)
    {
        value = string.Empty;
        if (node is JsonValue jv && jv.TryGetValue<string>(out var s))
        {
            value = s;
            return true;
        }
        return false;
    }
}
